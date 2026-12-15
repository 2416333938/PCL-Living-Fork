// SPDX-License-Identifier: MPL-2.0
// Copyright (c) 2026 PCL Living Fork contributors.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using PCLLF.Agent.Core.Bridges;
using PCLLF.Agent.Core.Security;
using PCLLF.Agent.Core.Workspace;

namespace PCLLF.Agent.Core.Tools;

/// <summary>
/// Multi-root workspace file &amp; diff tools enforcing AgentWorkspaceGuard, instance lock checks,
/// and automatic EnvironmentHistory restore points prior to mutating game instance files.
/// </summary>
public sealed class WorkspaceFileTools
{
    private const int DefaultMaxReadLines = 250;
    private const int MaxReadChars = 32_768;
    private const int MaxGlobResults = 200;
    private const int MaxGrepMatches = 120;
    private const long MaxGrepFileBytes = 2 * 1024 * 1024;

    private readonly AgentWorkspaceGuard _guard;
    private readonly ILauncherWorkspaceBridge _workspaceBridge;
    private readonly IAgentApprovalGate _approvalGate;

    public WorkspaceFileTools(
        AgentWorkspaceGuard guard,
        ILauncherWorkspaceBridge workspaceBridge,
        IAgentApprovalGate approvalGate)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _workspaceBridge = workspaceBridge ?? throw new ArgumentNullException(nameof(workspaceBridge));
        _approvalGate = approvalGate ?? throw new ArgumentNullException(nameof(approvalGate));
    }

    public IReadOnlyList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(GetWorkspaceRoots, "workspace_roots", "List all registered PCLLF workspace roots (PCL directory, registered game directories, active folder and active instance)."),
        AIFunctionFactory.Create(ListDirectory, "fs_list", "List files and subdirectories in a directory inside the PCLLF workspace."),
        AIFunctionFactory.Create(GlobFiles, "fs_glob", "Find files matching a wildcard pattern (e.g. '*.toml', '*.json', '*.log') inside a workspace directory, skipping assets/libraries/region binaries by default."),
        AIFunctionFactory.Create(ReadFile, "fs_read", "Read a UTF-8 text file with 1-based line numbers and bounded truncation. Ideal for reading Minecraft config/, options.txt, kubejs/, and logs/."),
        AIFunctionFactory.Create(GrepFiles, "fs_grep", "Search text or regex across files in a workspace directory (e.g. config/ or logs/)."),
        AIFunctionFactory.Create(EditFileAsync, "fs_edit", "Replace an exact unique text snippet in a workspace file, returning a unified diff preview. Automatically creates a restore point when modifying a game instance."),
        AIFunctionFactory.Create(WriteFileAsync, "fs_write", "Create or overwrite a text file inside the workspace. Automatically creates a restore point when modifying a game instance."),
        AIFunctionFactory.Create(DeleteFileAsync, "fs_delete", "Delete a file inside the workspace after approval. Automatically creates a restore point when deleting inside a game instance.")
    ];

    public string GetWorkspaceRoots()
    {
        AgentWorkspaceSnapshot snapshot = _guard.GetSnapshot();
        return AgentJson.Serialize(new
        {
            launcherBaseDirectory = snapshot.LauncherBaseDirectory,
            selectedGameDirectory = snapshot.SelectedGameDirectory,
            activeInstanceDirectory = snapshot.ActiveInstanceDirectory,
            activeInstanceName = snapshot.ActiveInstanceName,
            defaultWorkingDirectory = snapshot.DefaultWorkingDirectory,
            roots = snapshot.Roots.Select(r => new { r.Name, r.Path, kind = r.Kind.ToString() })
        });
    }

    public string ListDirectory(
        [Description("Directory path (relative to default workspace cwd or absolute). Omit for default cwd.")] string? path = null,
        [Description("Maximum entries to return (1-200).")] int maxEntries = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = string.IsNullOrWhiteSpace(path) ? _guard.GetSnapshot().DefaultWorkingDirectory : path;
        WorkspacePathResolution resolved = _guard.Resolve(target);
        if (!resolved.IsInsideWorkspace)
        {
            return JsonError(resolved.DenialReason ?? "Path outside workspace.");
        }

        if (!Directory.Exists(resolved.ResolvedPhysicalPath))
        {
            return JsonError($"Directory not found: {resolved.ResolvedPhysicalPath}");
        }

        int cap = Math.Clamp(maxEntries, 1, 200);
        var entries = new List<object>();
        int total = 0;

        var first = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in Directory.EnumerateFileSystemEntries(resolved.ResolvedPhysicalPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SkipEntry(entry)) continue;
            total++;
            first.Add(entry);
            if (first.Count > cap) first.Remove(first.Max!);
        }
        foreach (string entry in first)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isDir = Directory.Exists(entry);
            long? size = isDir ? null : TryGetFileLength(entry);
            entries.Add(new
            {
                name = Path.GetFileName(entry),
                kind = isDir ? "dir" : "file",
                sizeBytes = size
            });
        }

        return AgentJson.Serialize(new
        {
            directory = resolved.ResolvedPhysicalPath,
            root = resolved.MatchedRoot?.Name,
            totalEntries = total,
            truncated = total > cap,
            entries
        });
    }

    public string GlobFiles(
        [Description("Wildcard file pattern, e.g. '*.toml', '*.json5', '*crash*.txt'.")] string pattern,
        [Description("Starting directory inside workspace. Defaults to current working directory.")] string? directory = null,
        [Description("Include normally ignored large directories like assets/libraries/region.")] bool includeIgnored = false,
        [Description("Maximum number of matches (1-200).")] int maxResults = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return JsonError("Pattern must be non-empty.");
        }

        string startDir = string.IsNullOrWhiteSpace(directory) ? _guard.GetSnapshot().DefaultWorkingDirectory : directory;
        WorkspacePathResolution resolved = _guard.Resolve(startDir);
        if (!resolved.IsInsideWorkspace)
        {
            return JsonError(resolved.DenialReason ?? "Directory outside workspace.");
        }

        if (!Directory.Exists(resolved.ResolvedPhysicalPath))
        {
            return JsonError($"Directory not found: {resolved.ResolvedPhysicalPath}");
        }

        int cap = Math.Clamp(maxResults, 1, MaxGlobResults);
        Regex matcher = WildcardToRegex(pattern.Trim());
        var matches = new List<string>();
        bool truncated = false;

        foreach (string file in EnumerateWorkspaceFiles(resolved.ResolvedPhysicalPath, includeIgnored, cancellationToken))
        {
            string rel = Path.GetRelativePath(resolved.ResolvedPhysicalPath, file);
            if (matcher.IsMatch(Path.GetFileName(file)) || matcher.IsMatch(rel.Replace('\\', '/')))
            {
                if (matches.Count >= cap)
                {
                    truncated = true;
                    break;
                }

                matches.Add(file);
            }
        }

        return AgentJson.Serialize(new
        {
            directory = resolved.ResolvedPhysicalPath,
            pattern,
            count = matches.Count,
            truncated,
            files = matches
        });
    }

    public string ReadFile(
        [Description("Path to the text file inside the PCLLF workspace.")] string path,
        [Description("1-based start line (default 1).")] int startLine = 1,
        [Description("Maximum lines to read (1-600, default 250).")] int maxLines = DefaultMaxReadLines,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WorkspacePathResolution resolved = _guard.Resolve(path);
        if (!resolved.IsInsideWorkspace)
        {
            return JsonError(resolved.DenialReason ?? "Path outside workspace.");
        }

        if (!File.Exists(resolved.ResolvedPhysicalPath))
        {
            return JsonError($"File not found: {resolved.ResolvedPhysicalPath}");
        }

        int safeStart = Math.Max(1, startLine);
        int safeCount = Math.Clamp(maxLines, 1, 600);

        var sb = new StringBuilder();
        int currentLine = 0;
        int emittedLines = 0;
        bool truncatedByChars = false;
        bool hasMoreLines = false;

        var sanitizer = new PCLCS.LogExportBackend.LineSanitizer();
        using var reader = new StreamReader(resolved.ResolvedPhysicalPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentLine++;
            line = sanitizer.Clean(line);
            if (currentLine < safeStart) continue;

            if (emittedLines >= safeCount)
            {
                hasMoreLines = true;
                break;
            }

            string formatted = $"{currentLine}: {line}\n";
            if (sb.Length + formatted.Length > MaxReadChars)
            {
                truncatedByChars = true;
                hasMoreLines = true;
                break;
            }

            sb.Append(formatted);
            emittedLines++;
        }

        return AgentJson.Serialize(new
        {
            path = resolved.ResolvedPhysicalPath,
            startLine = safeStart,
            endLine = emittedLines == 0 ? safeStart - 1 : safeStart + emittedLines - 1,
            emittedLines,
            hasMoreLines,
            truncatedByChars,
            content = sb.ToString()
        });
    }

    public string GrepFiles(
        [Description("Plain text or regular expression pattern to search for.")] string pattern,
        [Description("Directory or file inside workspace. Defaults to current working directory.")] string? path = null,
        [Description("Treat pattern as regex (default false = literal case-insensitive substring).")] bool isRegex = false,
        [Description("Optional file wildcard filter, e.g. '*.toml' or '*.log'.")] string? fileFilter = null,
        [Description("Maximum matches to return (1-120).")] int maxMatches = 60,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return JsonError("Search pattern must be non-empty.");
        }

        string target = string.IsNullOrWhiteSpace(path) ? _guard.GetSnapshot().DefaultWorkingDirectory : path;
        WorkspacePathResolution resolved = _guard.Resolve(target);
        if (!resolved.IsInsideWorkspace)
        {
            return JsonError(resolved.DenialReason ?? "Path outside workspace.");
        }

        Regex? regex = null;
        if (isRegex)
        {
            try
            {
                regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                return JsonError($"Invalid regex: {ex.Message}");
            }
        }

        Regex? fileMatcher = string.IsNullOrWhiteSpace(fileFilter) ? null : WildcardToRegex(fileFilter.Trim());
        int cap = Math.Clamp(maxMatches, 1, MaxGrepMatches);
        var matches = new List<object>();
        bool truncated = false;

        IEnumerable<string> files = File.Exists(resolved.ResolvedPhysicalPath)
            ? [resolved.ResolvedPhysicalPath]
            : Directory.Exists(resolved.ResolvedPhysicalPath)
                ? EnumerateWorkspaceFiles(resolved.ResolvedPhysicalPath, includeIgnored: false, cancellationToken)
                : Array.Empty<string>();

        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fileMatcher is not null && !fileMatcher.IsMatch(Path.GetFileName(file))) continue;
            if (IsLikelyBinaryExtension(file)) continue;
            long? len = TryGetFileLength(file);
            if (len is null || len > MaxGrepFileBytes) continue;

            try
            {
                int lineNo = 0;
                var sanitizer = new PCLCS.LogExportBackend.LineSanitizer();
                foreach (string raw in File.ReadLines(file))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string line = sanitizer.Clean(raw);
                    lineNo++;
                    bool hit = regex is not null
                        ? regex.IsMatch(line)
                        : line.Contains(pattern, StringComparison.OrdinalIgnoreCase);

                    if (!hit) continue;

                    if (matches.Count >= cap)
                    {
                        truncated = true;
                        break;
                    }

                    string preview = line.Length > 240 ? line[..240] + "..." : line;
                    matches.Add(new { file, line = lineNo, text = preview });
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return JsonError("Search timed out. Narrow the directory or simplify the pattern.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable or locked files during search.
            }

            if (truncated) break;
        }

        return AgentJson.Serialize(new
        {
            target = resolved.ResolvedPhysicalPath,
            pattern,
            count = matches.Count,
            truncated,
            matches
        });
    }

    public async Task<string> EditFileAsync(
        [Description("Path to the file to edit inside workspace.")] string path,
        [Description("Exact existing snippet to replace. Must match once unless replaceAll is true.")] string oldText,
        [Description("Replacement text.")] string newText,
        [Description("Short reason recorded in approval dialog and EnvironmentHistory restore point.")] string reason,
        [Description("Replace all occurrences instead of requiring a unique match.")] bool replaceAll = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            return JsonError("oldText must be non-empty.");
        }

        WorkspacePathResolution resolved = _guard.Resolve(path);
        string? writeGuardError = CheckWritePreconditions(resolved);
        if (writeGuardError is not null)
        {
            return JsonError(writeGuardError);
        }

        if (!File.Exists(resolved.ResolvedPhysicalPath))
        {
            return JsonError($"File not found: {resolved.ResolvedPhysicalPath}");
        }

        string original = await File.ReadAllTextAsync(resolved.ResolvedPhysicalPath, cancellationToken).ConfigureAwait(false);
        int occurrences = CountOccurrences(original, oldText);
        if (occurrences == 0)
        {
            return JsonError("oldText was not found in the file. Read the file first and supply an exact match.");
        }

        if (!replaceAll && occurrences > 1)
        {
            return JsonError($"oldText matched {occurrences} times. Provide more surrounding context for a unique match or set replaceAll=true.");
        }

        string updated = replaceAll
            ? original.Replace(oldText, newText, StringComparison.Ordinal)
            : ReplaceFirst(original, oldText, newText);

        string diff = BuildSimpleUnifiedDiff(resolved.ResolvedPhysicalPath, oldText, newText);
        AgentApprovalDecision decision = await _approvalGate.RequestApprovalAsync(
            new AgentApprovalRequest(
                "fs_edit",
                AgentApprovalTier.L1ScopedWrite,
                $"Edit '{Path.GetFileName(resolved.ResolvedPhysicalPath)}': {reason}",
                diff,
                ScopeKey: $"fs_write:{resolved.MatchedRoot?.Path}"),
            cancellationToken).ConfigureAwait(false);

        if (!decision.IsApproved)
        {
            return JsonError(decision.Reason ?? "Edit denied by user.");
        }

        LauncherRestorePointInfo? restorePoint = await _workspaceBridge.EnsureRestorePointAsync(
            resolved.ResolvedPhysicalPath,
            $"AI edit ({Path.GetFileName(resolved.ResolvedPhysicalPath)}): {reason}",
            cancellationToken).ConfigureAwait(false);

        await WriteUtf8PreservingBomAsync(resolved.ResolvedPhysicalPath, updated, cancellationToken).ConfigureAwait(false);

        return AgentJson.Serialize(new
        {
            ok = true,
            path = resolved.ResolvedPhysicalPath,
            replacements = replaceAll ? occurrences : 1,
            restorePointId = restorePoint?.Id,
            diff
        });
    }

    public async Task<string> WriteFileAsync(
        [Description("Target file path inside workspace.")] string path,
        [Description("Full UTF-8 file content to write.")] string content,
        [Description("Short reason recorded in approval dialog and restore point.")] string reason,
        CancellationToken cancellationToken = default)
    {
        WorkspacePathResolution resolved = _guard.Resolve(path);
        string? writeGuardError = CheckWritePreconditions(resolved);
        if (writeGuardError is not null)
        {
            return JsonError(writeGuardError);
        }

        bool existed = File.Exists(resolved.ResolvedPhysicalPath);
        AgentApprovalDecision decision = await _approvalGate.RequestApprovalAsync(
            new AgentApprovalRequest(
                "fs_write",
                AgentApprovalTier.L1ScopedWrite,
                $"{(existed ? "Overwrite" : "Create")} '{resolved.ResolvedPhysicalPath}': {reason}",
                $"Bytes: {Encoding.UTF8.GetByteCount(content)}",
                ScopeKey: $"fs_write:{resolved.MatchedRoot?.Path}"),
            cancellationToken).ConfigureAwait(false);

        if (!decision.IsApproved)
        {
            return JsonError(decision.Reason ?? "Write denied by user.");
        }

        LauncherRestorePointInfo? restorePoint = await _workspaceBridge.EnsureRestorePointAsync(
            resolved.ResolvedPhysicalPath,
            $"AI write ({Path.GetFileName(resolved.ResolvedPhysicalPath)}): {reason}",
            cancellationToken).ConfigureAwait(false);

        string? parentDir = Path.GetDirectoryName(resolved.ResolvedPhysicalPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await File.WriteAllTextAsync(resolved.ResolvedPhysicalPath, content, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        return AgentJson.Serialize(new
        {
            ok = true,
            path = resolved.ResolvedPhysicalPath,
            created = !existed,
            bytesWritten = Encoding.UTF8.GetByteCount(content),
            restorePointId = restorePoint?.Id
        });
    }

    public async Task<string> DeleteFileAsync(
        [Description("Target file path inside workspace to delete.")] string path,
        [Description("Short reason for deletion.")] string reason,
        CancellationToken cancellationToken = default)
    {
        WorkspacePathResolution resolved = _guard.Resolve(path);
        string? writeGuardError = CheckWritePreconditions(resolved);
        if (writeGuardError is not null)
        {
            return JsonError(writeGuardError);
        }

        if (!File.Exists(resolved.ResolvedPhysicalPath))
        {
            return JsonError($"File not found: {resolved.ResolvedPhysicalPath}");
        }

        AgentApprovalDecision decision = await _approvalGate.RequestApprovalAsync(
            new AgentApprovalRequest(
                "fs_delete",
                AgentApprovalTier.L2HighRisk,
                $"Delete file '{resolved.ResolvedPhysicalPath}': {reason}",
                resolved.ResolvedPhysicalPath),
            cancellationToken).ConfigureAwait(false);

        if (!decision.IsApproved)
        {
            return JsonError(decision.Reason ?? "Delete denied by user.");
        }

        LauncherRestorePointInfo? restorePoint = await _workspaceBridge.EnsureRestorePointAsync(
            resolved.ResolvedPhysicalPath,
            $"AI delete ({Path.GetFileName(resolved.ResolvedPhysicalPath)}): {reason}",
            cancellationToken).ConfigureAwait(false);

        File.Delete(resolved.ResolvedPhysicalPath);

        return AgentJson.Serialize(new
        {
            ok = true,
            deletedPath = resolved.ResolvedPhysicalPath,
            restorePointId = restorePoint?.Id
        });
    }

    private string? CheckWritePreconditions(WorkspacePathResolution resolved)
    {
        if (!resolved.IsInsideWorkspace)
        {
            return resolved.DenialReason ?? "Target path is outside registered PCLLF workspace roots.";
        }

        if (resolved.IsProtectedSelfBinary)
        {
            return "Modifying or deleting the running PCL launcher executable is forbidden.";
        }

        if (_workspaceBridge.IsPathInLockedInstance(resolved.ResolvedPhysicalPath, out string? lockedName))
        {
            return $"Instance '{lockedName}' is currently locked (running or in an active file operation). Wait until it finishes before modifying files.";
        }

        return null;
    }

    private static bool SkipEntry(string path)
    {
        if (AgentWorkspaceGuard.IsSensitivePath(path)) return true;
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static IEnumerable<string> EnumerateWorkspaceFiles(string rootDir, bool includeIgnored, CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = stack.Pop();
            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos().GetEnumerator();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            using var iterator = entries;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { if (!iterator.MoveNext()) break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { break; }
                var entry = iterator.Current;
                string path = entry.FullName;
                if (SkipEntry(path)) continue;
                if (entry is DirectoryInfo)
                {
                    if (includeIgnored || !AgentWorkspaceGuard.IsIgnoredSearchDirectory(path)) stack.Push(path);
                }
                else yield return path;
            }
        }
    }

    private static Regex WildcardToRegex(string pattern)
    {
        string escaped = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static bool IsLikelyBinaryExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".jar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mca", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dat", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gz", StringComparison.OrdinalIgnoreCase);
    }

    private static long? TryGetFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return null; }
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        int index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), newValue, text.AsSpan(index + oldValue.Length));
    }

    private static async Task WriteUtf8PreservingBomAsync(string path, string content, CancellationToken ct)
    {
        bool hasBom = false;
        if (File.Exists(path))
        {
            byte[] header = new byte[3];
            await using FileStream fs = File.OpenRead(path);
            int read = await fs.ReadAsync(header.AsMemory(0, 3), ct).ConfigureAwait(false);
            hasBom = read == 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF;
        }

        await File.WriteAllTextAsync(path, content, new UTF8Encoding(hasBom), ct).ConfigureAwait(false);
    }

    private static string BuildSimpleUnifiedDiff(string filePath, string oldText, string newText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{Path.GetFileName(filePath)}");
        sb.AppendLine($"+++ b/{Path.GetFileName(filePath)}");
        foreach (string line in oldText.Replace("\r\n", "\n").Split('\n'))
        {
            sb.AppendLine("-" + line);
        }

        foreach (string line in newText.Replace("\r\n", "\n").Split('\n'))
        {
            sb.AppendLine("+" + line);
        }

        return sb.ToString();
    }

    private static string JsonError(string message) =>
        AgentJson.Serialize(new { ok = false, error = message });
}
