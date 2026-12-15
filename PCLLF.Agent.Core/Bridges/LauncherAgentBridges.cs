// SPDX-License-Identifier: MPL-2.0
// Copyright (c) 2026 PCL Living Fork contributors.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using PCLLF.Agent.Core.Workspace;

namespace PCLLF.Agent.Core.Bridges;

public enum LauncherShellKind
{
    Classic = 0,
    GlassWorkbench = 1
}

public sealed record LauncherInstanceSummary(
    string Id,
    string Name,
    string GameRoot,
    string InstanceDirectory,
    string? MinecraftVersion,
    string? LoaderSummary,
    bool IsSelected,
    bool IsIsolated,
    bool IsLocked);

public sealed record LauncherModEntry(
    string FileName,
    string FullPath,
    string? ModId,
    string? DisplayName,
    string? Version,
    string? Loader,
    bool IsEnabled);

public sealed record LauncherModIssue(
    string Severity,
    string Kind,
    string ModId,
    string Message,
    string? Suggestion = null);

public sealed record LauncherModInspectionResult(
    string InstanceName,
    string ModsDirectory,
    IReadOnlyList<LauncherModEntry> Mods,
    IReadOnlyList<LauncherModIssue> Issues);

public sealed record LauncherEnvironmentChangeItem(
    string ChangeType,
    string RelativePath,
    string? Detail = null);

public sealed record LauncherCrashAnalysisResult(
    string InstanceName,
    string? CrashReportPath,
    string? LatestLogPath,
    string? RuleEngineSummary,
    IReadOnlyList<LauncherEnvironmentChangeItem> RecentChanges,
    string? KeyLogExcerpts);

public sealed record LauncherRestorePointInfo(
    string Id,
    DateTimeOffset CreatedAt,
    string Reason,
    string InstanceName);

public sealed record LauncherResourceSearchHit(
    string Source,
    string ProjectId,
    string Title,
    string Summary,
    string? Url,
    IReadOnlyList<string> SupportedLoaders);

/// <summary>
/// Sanitized account metadata returned to the LLM. Never includes OAuth tokens, passwords, or raw ciphertext.
/// </summary>
public sealed record LauncherAccountSummary(
    string Provider,
    string DisplayName,
    string? Uuid,
    bool IsActive,
    string? StatusNote = null);

public sealed record LauncherSkinSiteSummary(
    string Name,
    string ApiUrl,
    bool IsSelected);

public sealed record LauncherAccountsSnapshot(
    string ActiveProvider,
    string? ActiveDisplayName,
    IReadOnlyList<LauncherAccountSummary> Accounts,
    IReadOnlyList<string> OfflineProfiles,
    IReadOnlyList<LauncherSkinSiteSummary> SkinSites);

public sealed record LauncherAccountActionResult(
    bool Success,
    string Message,
    string? ActiveDisplayName = null);

public sealed record SystemHardwareSnapshot(
    string OsDescription,
    string Architecture,
    int CpuLogicalCores,
    long? TotalMemoryMb,
    long? AvailableMemoryMb,
    IReadOnlyList<string> DiscoveredJavaPaths,
    string? ProxySummary = null);

/// <summary>
/// Workspace, instance lock, and restore-point bridge implemented by Main.
/// </summary>
public interface ILauncherWorkspaceBridge
{
    AgentWorkspaceSnapshot GetWorkspaceSnapshot();
    bool IsPathInLockedInstance(string fullPath, out string? instanceName);
    Task<LauncherRestorePointInfo?> EnsureRestorePointAsync(
        string targetPath,
        string reason,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Live launcher settings bridge (marshaled to UI dispatcher in Main for hot-reload callbacks).
/// </summary>
public interface ILauncherSettingsBridge
{
    LauncherShellKind ActiveShell { get; }
    // Resolve once, before approval, so switching instances cannot redirect an edit or its undo.
    Task<string?> ResolveInstancePathAsync(string? instanceId, CancellationToken cancellationToken);
    Task<object?> GetSettingAsync(string key, string? instanceId = null, CancellationToken cancellationToken = default);
    Task SetSettingAsync(string key, object? value, string? instanceId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Dedicated account management bridge. Credentials stay strictly inside local memory/registry.
/// </summary>
public interface ILauncherAccountBridge
{
    Task<LauncherAccountsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> SwitchAccountAsync(string provider, string accountIdentifier, CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> ManageOfflineProfileAsync(string action, string playerName, CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> StartMicrosoftSignInAsync(CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> SignOutMicrosoftAsync(string? accountIdentifier = null, CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> ManageSkinSiteAsync(string action, string? name, string? apiUrl, CancellationToken cancellationToken = default);
    Task<LauncherAccountActionResult> ResetCredentialsAsync(string provider, CancellationToken cancellationToken = default);
}

/// <summary>
/// Diagnostics bridge wrapping PCLLF's ModCrash, RecentEnvironmentChanges, ModDependencyInspector, and ResourceSearcher.
/// </summary>
public interface ILauncherDiagnosticsBridge
{
    Task<IReadOnlyList<LauncherInstanceSummary>> ListInstancesAsync(CancellationToken cancellationToken = default);
    Task<LauncherModInspectionResult> InspectModsAsync(string? instanceId = null, CancellationToken cancellationToken = default);
    Task<LauncherCrashAnalysisResult> AnalyzeCrashAsync(string? instanceId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LauncherRestorePointInfo>> ListRestorePointsAsync(string? instanceId = null, CancellationToken cancellationToken = default);
    Task<LauncherRestorePointInfo> CreateRestorePointAsync(string reason, string? instanceId = null, CancellationToken cancellationToken = default);
    Task<string> ToggleModAsync(string fileNameOrModId, bool enable, string? instanceId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LauncherResourceSearchHit>> SearchResourcesAsync(
        string query,
        string resourceType = "mod",
        string? minecraftVersion = null,
        string? loader = null,
        int limit = 10,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Platform/system adapter (Windows Job Object, hardware/Java info, Explorer, clipboard, optional GUI automation).
/// </summary>
public interface ISystemPlatformBridge
{
    Task<SystemHardwareSnapshot> GetSystemInfoAsync(CancellationToken cancellationToken = default);
    Task<bool> OpenPathInExplorerAsync(string fullPath, CancellationToken cancellationToken = default);
    Task<string?> ReadClipboardTextAsync(CancellationToken cancellationToken = default);
    Task WriteClipboardTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Optional hook to attach spawned child processes to a Windows Job Object so no orphan processes survive host exit.
    /// </summary>
    void TrackChildProcess(System.Diagnostics.Process process);
}

public sealed record WorldPreviewTarget(string Seed,string Version,int Dimension,int X,int Z);
public sealed record StructurePrediction(string Name,int X,int Z,string GeneratorVersion);
public interface IWorldPreviewBridge {
    Task<StructurePrediction?> FindAsync(WorldPreviewTarget query,string structure,CancellationToken token);
    Task<bool> OpenAsync(WorldPreviewTarget query,CancellationToken token);
}

/// <summary>Aggregated host bridges passed into PclAgentRuntime. Optional bridges may be omitted in headless setups.</summary>
public sealed class LauncherAgentHostBridges
{
    public required ILauncherWorkspaceBridge Workspace { get; init; }
    public ILauncherSettingsBridge? Settings { get; init; }
    public ILauncherAccountBridge? Accounts { get; init; }
    public ILauncherDiagnosticsBridge? Diagnostics { get; init; }
    public ISystemPlatformBridge? Platform { get; init; }
    public IWorldPreviewBridge? WorldPreview { get; init; }
}
