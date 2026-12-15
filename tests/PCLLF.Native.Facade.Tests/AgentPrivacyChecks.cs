// SPDX-License-Identifier: MPL-2.0
using PCL;
using PCLLF.Agent.Core.Runtime;
using PCLLF.Agent.Core.Web;

namespace PCLLF.Native.Facade.Tests;

internal static class AgentPrivacyChecks
{
    internal static void CheckSettings(FixtureEnvironment environment)
    {
        var slot = Native.State(typeof(ModMinecraft), "_McInstanceSelected");
        var prior = slot.GetValue(null);
        try {
            var bridge = new LauncherAgentSettingsBridge();
            var tools = new PCLLF.Agent.Core.Tools.LauncherSettingsTools(bridge, new PCLLF.Agent.Core.Security.SessionScopedApprovalGate());
            slot.SetValue(null, null);
            var response = tools.SearchSettingsAsync("内存").GetAwaiter().GetResult();
            Native.Check(response.Contains("VersionRamType") && response.Contains("LaunchRamType") && response.Contains("\"needsInstance\":true"),
                "Mixed-scope search lost results.");
            var missing = tools.GetSettingsAsync(["LaunchRamType", "VersionRamType"]).GetAwaiter().GetResult();
            Native.Check(missing.Contains("\"ok\":false") && missing.Contains("LaunchRamType"), "Missing instance hid the global value.");
            var selected = BackupResourceChecks.Instance(Path.Combine(environment.Data, "versions", "test"));
            slot.SetValue(null, selected);
            BackupResourceChecks.Cache(selected, "VersionRamType", 1);
            var current = bridge.GetSettingAsync("VersionRamType").GetAwaiter().GetResult();
            Native.Check(Equals(current, 1), "Instance query did not use selected instance.");
            var result = tools.GetSettingsAsync(["VersionRamType"]).GetAwaiter().GetResult();
            Native.Check(result.Contains("\"VersionRamType\":1"), "Implicit instance was not resolved by settings_get.");
            var unknown = tools.GetSettingsAsync(["VersionRamType"], "missing-instance").GetAwaiter().GetResult();
            Native.Check(unknown.Contains("\"ok\":false"), "Unknown instance silently fell back to selected instance.");
            foreach (var item in PCLLF.Agent.Core.Settings.LauncherSettingsCatalog.Default.All) {
                Native.Check(Settings.Entries.TryGetValue(item.Key, out var setting) &&
                    (setting.Source == Settings.Sources.Instance) == (item.Scope == PCLLF.Agent.Core.Settings.LauncherSettingScope.Instance),
                    "Setting scope/name mismatch: " + item.Key);
            }
        } finally { slot.SetValue(null, prior); }
        environment.AssertNoForbiddenIo();
    }

    internal static void Run(FixtureEnvironment environment)
    {
        var saved = new LauncherAgentConfig {
            BaseUrl = "https://example.invalid/A/v1", ApiKey = "fake-key",
            WebSearchBackend = WebSearchBackendKind.Brave, WebSearchBaseUrl = "https://search.invalid/v1"
        };
        Native.Check(!saved.EnableSystemShellTools && !saved.EnableWebSearchTools && !saved.EnableHostedWebSearch,
            "System and web tools must require explicit activation.");
        Native.Check(saved.MatchesModel(saved.ProviderKind, saved.BaseUrl + "/") &&
            !saved.MatchesModel(saved.ProviderKind, "https://example.invalid/a/v1") &&
            !saved.MatchesModel(saved.ProviderKind, "https://other.invalid/A/v1") &&
            !saved.MatchesModel(saved.ProviderKind, "http://127.0.0.1:11434/v1") &&
            !saved.MatchesModel(AgentModelProviderKind.Anthropic, saved.BaseUrl), "Unexpected model credential reuse.");
        Native.Check(saved.MatchesSearch(saved.WebSearchBackend, saved.WebSearchBaseUrl) &&
            !saved.MatchesSearch(WebSearchBackendKind.Tavily, saved.WebSearchBaseUrl) &&
            !saved.MatchesSearch(saved.WebSearchBackend, "https://elsewhere.invalid/v1"), "Unexpected search credential reuse.");

        Native.Check(saved.SameRuntime(saved with { CachedModels = ["fixture"] }) &&
            !saved.SameRuntime(saved with { WebSearchApiKey = "changed" }) &&
            !saved.SameRuntime(saved with { EnableSystemShellTools = true }), "Tool permissions and keys must invalidate sessions.");
        var cache = Native.Field(typeof(LauncherAgentConfigStore), "_cached");
        var prior = cache.GetValue(null);
        try {
            cache.SetValue(null, saved);
            var page = new GlassAgentSettingsPage(() => { });
            var modelKey = (System.Windows.Controls.PasswordBox)Native.Get(page, "_apiKeyBox")!;
            var searchKey = (System.Windows.Controls.PasswordBox)Native.Get(page, "_searchApiKeyBox")!;
            modelKey.Password = searchKey.Password = "fixture-only";
            ((System.Windows.Controls.TextBox)Native.Get(page, "_baseUrlBox")!).Text = "https://other.invalid/";
            Native.Check(modelKey.Password.Length == 0 && searchKey.Password.Length > 0, "Model endpoint retained a draft key.");
            ((System.Windows.Controls.TextBox)Native.Get(page, "_searchBaseUrlBox")!).Text = "https://search2.invalid/";
            Native.Check(searchKey.Password.Length == 0, "Search endpoint retained a draft key.");
        } finally { cache.SetValue(null, prior); }
        string? priorProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        try {
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "https://user:fixture-password@example.invalid");
            using var platform = new LauncherAgentPlatformBridge();
            var info = platform.GetSystemInfoAsync().GetAwaiter().GetResult();
            Native.Check(info.ProxySummary == "已配置代理", "System information exposed proxy details.");
        } finally { Environment.SetEnvironmentVariable("HTTPS_PROXY", priorProxy); }

        string path = Path.Combine(environment.Root, "fixture-chat.json");
        File.WriteAllText(path, """[{"Id":"first","Title":"private fixture","Messages":[{"Text":"hello from history"}]}]""");
        var migrated = LauncherAgentChatHistoryStore.ReadHistory(path, migrate: true);
        var encrypted = File.ReadAllText(path);
        Native.Check(migrated?.Single().Title == "private fixture" && !encrypted.Contains("private fixture") &&
            !encrypted.Contains("hello from history") && encrypted.StartsWith("PCLLF-CHAT-DPAPI-1:", StringComparison.Ordinal),
            "History migration failed to protect existing data.");
        var restored = LauncherAgentChatHistoryStore.ReadHistory(path, migrate: true);
        Native.Check(restored?.Single().Messages.Single().Text == "hello from history" &&
            File.ReadAllText(path) == encrypted, "Encrypted chat history did not round-trip.");
        File.WriteAllText(path, encrypted[..^8]);
        Native.Check(LauncherAgentChatHistoryStore.ReadHistory(path, migrate: true) is null &&
            File.ReadAllText(path) == encrypted[..^8], "Damaged history must not be replaced by an empty list.");
        environment.AssertNoForbiddenIo();
    }
}
