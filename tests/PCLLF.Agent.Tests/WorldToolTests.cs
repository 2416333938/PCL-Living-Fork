// SPDX-License-Identifier: MPL-2.0
#nullable enable
using PCLLF.Agent.Core.Bridges;
using PCLLF.Agent.Core.Tools;
namespace PCLLF.Agent.Tests;

internal sealed class WorldToolTests : IWorldPreviewBridge
{
    int calls;
    public Task<StructurePrediction?> FindAsync(WorldPreviewTarget query, string name, CancellationToken ct)
    {
        calls++;
        return Task.FromResult<StructurePrediction?>(new(name, 12, -4, "26.2"));
    }
    public Task<bool> OpenAsync(WorldPreviewTarget query, CancellationToken ct) { calls++; return Task.FromResult(true); }
    public static async Task Run()
    {
        var host = new WorldToolTests();
        var tools = new WorldPreviewTools(host);
        if (tools.CreateTools().Count != 2) throw new Exception("Missing preview tools");
        string result = await tools.FindAsync("private seed", "26.3", "village");
        if (!result.Contains("village") || result.Contains("private seed")) throw new Exception("Unexpected prediction data");
        await tools.OpenAsync("12345", "26.3", 12, -4);
        await tools.OpenAsync("12345", "26.3", int.MinValue, 0);
        await tools.FindAsync("12345", "../../test", "village");
        if (host.calls != 2) throw new Exception("Invalid arguments reached the launcher");
    }
}
