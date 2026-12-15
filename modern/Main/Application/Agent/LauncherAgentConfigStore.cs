// SPDX-License-Identifier: MPL-2.0
// Copyright (c) 2026 PCL Living Fork contributors.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Microsoft.Extensions.AI;
using MeloongCore;
using PCLCS;
using PCLLF.Agent.Core.Runtime;
using PCLLF.Agent.Core.Security;
using PCLLF.Agent.Core.Web;

namespace PCL;

internal sealed record LauncherAgentConfig
{
    public bool Enabled { get; init; }
    public AgentModelProviderKind ProviderKind { get; init; } = AgentModelProviderKind.OpenAICompatible;
    public string BaseUrl { get; init; } = "https://api.deepseek.com/v1";
    public string ModelId { get; init; } = "deepseek-chat";
    public string ApiKey { get; init; } = string.Empty;
    public AgentReasoningEffortLevel ReasoningEffort { get; init; } = AgentReasoningEffortLevel.Auto;
    public AgentApprovalMode ApprovalMode { get; init; } = AgentApprovalMode.Ask;
    public IReadOnlyList<string> CachedModels { get; init; } = Array.Empty<string>();
    public string CachedModelsEndpoint { get; init; } = string.Empty;
    public bool EnableSystemShellTools { get; init; }
    public bool EnableWebSearchTools { get; init; }
    public bool EnableHostedWebSearch { get; init; }
    public bool EnableAgentSkills { get; init; } = true;
    public bool EnableMcpServers { get; init; }
    public bool ShowAssistantPersonaVisuals { get; init; } = true;
    public WebSearchBackendKind WebSearchBackend { get; init; } = WebSearchBackendKind.DuckDuckGoHtmlFallback;
    public string WebSearchBaseUrl { get; init; } = string.Empty;
    public string WebSearchApiKey { get; init; } = string.Empty;
    public int MaxContextWindowTokens { get; init; } = PclAgentOptions.DefaultContextWindowTokens;
    public int MaxOutputTokens { get; init; } = 8_192;
    public string CustomInstructions { get; init; } = string.Empty;

    // The path may identify a different tenant on the same gateway. Compare it case-sensitively.
    internal bool MatchesModel(AgentModelProviderKind kind, string url) =>
        kind == ProviderKind && BaseUrl.Trim().TrimEnd('/') == url.Trim().TrimEnd('/');

    internal bool MatchesSearch(WebSearchBackendKind kind, string url) =>
        kind == WebSearchBackend && WebSearchBaseUrl.Trim().TrimEnd('/') == url.Trim().TrimEnd('/');

    internal bool SameRuntime(LauncherAgentConfig other) =>
        this == (other with
        {
            CachedModels = CachedModels,
            CachedModelsEndpoint = CachedModelsEndpoint,
            ShowAssistantPersonaVisuals = ShowAssistantPersonaVisuals,
            ApprovalMode = ApprovalMode
        });

    internal bool IsLocalNoKeyEndpoint =>
        ProviderKind == AgentModelProviderKind.OpenAICompatible &&
        AgentModelCatalogService.IsLoopbackEndpoint(BaseUrl);

    internal bool HasModelCredentials =>
        !string.IsNullOrWhiteSpace(ModelId) &&
        (!string.IsNullOrWhiteSpace(ApiKey) || IsLocalNoKeyEndpoint);

    internal bool CanFetchModels =>
        !string.IsNullOrWhiteSpace(ApiKey) || IsLocalNoKeyEndpoint;

    internal IReadOnlyList<string> GetCachedModelsForCurrentEndpoint()
    {
        if (CachedModels.Count == 0) return Array.Empty<string>();
        string currentEndpoint = AgentModelCatalogService.BuildModelsEndpointUrl(ProviderKind, BaseUrl);
        return string.Equals(CachedModelsEndpoint, currentEndpoint, StringComparison.Ordinal)
            ? CachedModels
            : Array.Empty<string>();
    }

    internal AgentProviderConfig ToProviderConfig() => new()
    {
        Kind = ProviderKind,
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim(),
        ModelId = ModelId.Trim(),
        ApiKey = ApiKey.Trim(),
        MaxContextWindowTokens = MaxContextWindowTokens,
        MaxOutputTokens = MaxOutputTokens
    };

    internal PclAgentOptions ToAgentOptions(
        IReadOnlyList<AITool>? extraTools = null,
        IReadOnlyList<string>? connectedMcpServers = null,
        IReadOnlyList<IDisposable>? ownedDisposables = null) => new()
    {
        EnableSystemShellTools = EnableSystemShellTools,
        EnableWebSearchTools = EnableWebSearchTools,
        EnableHostedWebSearch = EnableHostedWebSearch,
        EnableAgentSkills = EnableAgentSkills,
        IncludeBuiltInSkills = EnableAgentSkills,
        SkillDirectories = EnableAgentSkills ? [LauncherAgentConfigStore.SkillsDirectory] : Array.Empty<string>(),
        ExtraTools = extraTools ?? Array.Empty<AITool>(),
        ConnectedMcpServers = connectedMcpServers ?? Array.Empty<string>(),
        OwnedDisposables = ownedDisposables ?? Array.Empty<IDisposable>(),
        MaxContextWindowTokens = MaxContextWindowTokens,
        MaxOutputTokens = MaxOutputTokens,
        ReasoningEffort = ReasoningEffort,
        CustomInstructions = string.IsNullOrWhiteSpace(CustomInstructions) ? null : CustomInstructions.Trim(),
        WebSearch = new WebSearchOptions
        {
            Backend = WebSearchBackend,
            BaseUrl = string.IsNullOrWhiteSpace(WebSearchBaseUrl) ? null : WebSearchBaseUrl.Trim(),
            ApiKey = string.IsNullOrWhiteSpace(WebSearchApiKey) ? null : WebSearchApiKey.Trim()
        }
    };
}

/// <summary>
/// Persists PCLLF Agent configuration per Windows user under AppData\PCL Living Fork\Agent.
/// API keys are device-encrypted with LegacySettingsCrypto and never logged or written in plaintext.
/// </summary>
internal static class LauncherAgentConfigStore
{
    private sealed class PersistedDto
    {
        public bool Enabled { get; set; }
        public AgentModelProviderKind ProviderKind { get; set; } = AgentModelProviderKind.OpenAICompatible;
        public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
        public string ModelId { get; set; } = "deepseek-chat";
        public string EncryptedApiKey { get; set; } = string.Empty;
        public AgentReasoningEffortLevel ReasoningEffort { get; set; } = AgentReasoningEffortLevel.Auto;
        public AgentApprovalMode ApprovalMode { get; set; } = AgentApprovalMode.Ask;
        public List<string> CachedModels { get; set; } = new();
        public string CachedModelsEndpoint { get; set; } = string.Empty;
        public bool EnableSystemShellTools { get; set; }
        public bool EnableWebSearchTools { get; set; }
        public bool EnableHostedWebSearch { get; set; }
        public bool? EnableAgentSkills { get; set; }
        public bool EnableMcpServers { get; set; }
        public bool? ShowAssistantPersonaVisuals { get; set; }
        public WebSearchBackendKind WebSearchBackend { get; set; } = WebSearchBackendKind.DuckDuckGoHtmlFallback;
        public string WebSearchBaseUrl { get; set; } = string.Empty;
        public string EncryptedWebSearchApiKey { get; set; } = string.Empty;
        public int MaxContextWindowTokens { get; set; } = PclAgentOptions.DefaultContextWindowTokens;
        public bool? UseDefaultContextWindow { get; set; }
        public int MaxOutputTokens { get; set; } = 8_192;
        public string CustomInstructions { get; set; } = string.Empty;
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static LauncherAgentConfig? _cached;

    internal static event Action? Changed;

    internal static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCL Living Fork", "Agent");

    internal static string SkillsDirectory => Path.Combine(DataDirectory, "skills");

    internal static string McpConfigFilePath => Path.Combine(DataDirectory, "mcp.json");

    private static string ConfigFilePath => Path.Combine(DataDirectory, "agent-config.json");

    private static string EncryptionKey => "PCL-Agent-" + ModBase.Identify;

    internal static LauncherAgentConfig Current
    {
        get
        {
            lock (Gate)
            {
                return _cached ??= LoadCore();
            }
        }
    }

    internal static void Save(LauncherAgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<string> cleanModels = (config.CachedModels ?? Array.Empty<string>())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .ToList();

        LauncherAgentConfig normalized = config with
        {
            ApprovalMode = Enum.IsDefined(config.ApprovalMode) ? config.ApprovalMode : AgentApprovalMode.Ask,
            CachedModels = cleanModels,
            CachedModelsEndpoint = config.CachedModelsEndpoint ?? string.Empty
        };

        lock (Gate)
        {
            Directory.CreateDirectory(DataDirectory);
            var dto = new PersistedDto
            {
                Enabled = normalized.Enabled,
                ProviderKind = normalized.ProviderKind,
                BaseUrl = normalized.BaseUrl ?? string.Empty,
                ModelId = normalized.ModelId ?? string.Empty,
                EncryptedApiKey = EncryptSecret(normalized.ApiKey),
                ReasoningEffort = normalized.ReasoningEffort,
                ApprovalMode = normalized.ApprovalMode,
                CachedModels = cleanModels,
                CachedModelsEndpoint = normalized.CachedModelsEndpoint,
                EnableSystemShellTools = normalized.EnableSystemShellTools,
                EnableWebSearchTools = normalized.EnableWebSearchTools,
                EnableHostedWebSearch = normalized.EnableHostedWebSearch,
                EnableAgentSkills = normalized.EnableAgentSkills,
                EnableMcpServers = normalized.EnableMcpServers,
                ShowAssistantPersonaVisuals = normalized.ShowAssistantPersonaVisuals,
                WebSearchBackend = normalized.WebSearchBackend,
                WebSearchBaseUrl = normalized.WebSearchBaseUrl ?? string.Empty,
                EncryptedWebSearchApiKey = EncryptSecret(normalized.WebSearchApiKey),
                MaxContextWindowTokens = Math.Clamp(normalized.MaxContextWindowTokens, 8_192, 2_000_000),
                UseDefaultContextWindow = normalized.MaxContextWindowTokens == PclAgentOptions.DefaultContextWindowTokens,
                MaxOutputTokens = Math.Clamp(normalized.MaxOutputTokens, 512, 131_072),
                CustomInstructions = normalized.CustomInstructions ?? string.Empty
            };

            string json = JsonSerializer.Serialize(dto, JsonOptions);
            string tempFile = ConfigFilePath + ".tmp";
            File.WriteAllText(tempFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempFile, ConfigFilePath, overwrite: true);
            _cached = normalized;
        }

        Changed?.Invoke();
    }

    internal static void ResetToDefaults() => Save(new LauncherAgentConfig());

    // Older builds persisted 128k even when the user never edited the window.
    internal static int ResolveContextWindow(int tokens, bool? useDefault) =>
        tokens <= 0 || (useDefault ?? (tokens == 128_000))
            ? PclAgentOptions.DefaultContextWindowTokens : Math.Clamp(tokens, 8_192, 2_000_000);

    private static LauncherAgentConfig LoadCore()
    {
        try
        {
            if (!File.Exists(ConfigFilePath))
            {
                return new LauncherAgentConfig();
            }

            string json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
            PersistedDto? dto = JsonSerializer.Deserialize<PersistedDto>(json);
            if (dto is null)
            {
                return new LauncherAgentConfig();
            }

            return new LauncherAgentConfig
            {
                Enabled = dto.Enabled,
                ProviderKind = dto.ProviderKind,
                BaseUrl = dto.BaseUrl ?? string.Empty,
                ModelId = dto.ModelId ?? string.Empty,
                ApiKey = DecryptSecret(dto.EncryptedApiKey),
                ReasoningEffort = Enum.IsDefined(dto.ReasoningEffort) ? dto.ReasoningEffort : AgentReasoningEffortLevel.Auto,
                ApprovalMode = Enum.IsDefined(dto.ApprovalMode) ? dto.ApprovalMode : AgentApprovalMode.Ask,
                CachedModels = dto.CachedModels?.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    ?? new List<string>(),
                CachedModelsEndpoint = dto.CachedModelsEndpoint ?? string.Empty,
                EnableSystemShellTools = dto.EnableSystemShellTools,
                EnableWebSearchTools = dto.EnableWebSearchTools,
                EnableHostedWebSearch = dto.EnableHostedWebSearch,
                EnableAgentSkills = dto.EnableAgentSkills ?? true,
                EnableMcpServers = dto.EnableMcpServers,
                ShowAssistantPersonaVisuals = dto.ShowAssistantPersonaVisuals ?? true,
                WebSearchBackend = dto.WebSearchBackend,
                WebSearchBaseUrl = dto.WebSearchBaseUrl ?? string.Empty,
                WebSearchApiKey = DecryptSecret(dto.EncryptedWebSearchApiKey),
                MaxContextWindowTokens = ResolveContextWindow(dto.MaxContextWindowTokens, dto.UseDefaultContextWindow),
                MaxOutputTokens = Math.Clamp(dto.MaxOutputTokens <= 0 ? 8_192 : dto.MaxOutputTokens, 512, 131_072),
                CustomInstructions = dto.CustomInstructions ?? string.Empty
            };
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "读取 Agent 配置失败，将使用默认配置");
            return new LauncherAgentConfig();
        }
    }

    private static string EncryptSecret(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        return LegacySettingsCrypto.Encrypt(plain, EncryptionKey);
    }

    private static string DecryptSecret(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return string.Empty;
        try
        {
            return LegacySettingsCrypto.Decrypt(cipher, EncryptionKey);
        }
        catch
        {
            return string.Empty;
        }
    }
}
