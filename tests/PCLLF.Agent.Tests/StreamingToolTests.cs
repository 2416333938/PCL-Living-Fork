// SPDX-License-Identifier: MPL-2.0
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PCLLF.Agent.Core.Bridges;
using PCLLF.Agent.Core.Runtime;
using PCLLF.Agent.Core.Security;

namespace PCLLF.Agent.Tests;

internal static partial class AgentCoreTestSuites
{
    public static async Task CheckContextWindowAsync()
    {
        Assert.Equal(813200, PclAgentOptions.CompactionThreshold(PclAgentOptions.DefaultContextWindowTokens), "Default trigger.");
        Assert.Equal(7783, PclAgentOptions.CompactionThreshold(8192), "Fractional threshold must round up.");
        var root = CreateTempDirectory("context");
        try {
            using var runtime = new PclAgentRuntime(new SteeringVerifyingFakeChatClient(), new LauncherAgentHostBridges {
                Workspace = new FakeWorkspaceBridge(root, root, null, null)
            }, new SessionScopedApprovalGate(), new PclAgentOptions { MaxContextWindowTokens = 8192 });
            var session = await runtime.CreateSessionAsync();
            for (int n = 0; n < 12; n++)
                await session.RunAsync("turn-" + n + " " + new string('测', 1900));
            var retained = runtime.HarnessAgent.GetService<InMemoryChatHistoryProvider>()!.GetMessages(session.InnerSession).ToArray();
            Assert.True(retained.Any(m => m.Text.StartsWith("turn-11 ")) && !retained.Any(m => m.Text.StartsWith("turn-0 ")),
                "Without usage, old turns should be evicted while the current turn survives.");
            Assert.True(session.EstimateHistoryTokens() < 8192, "Local estimates failed to bound context.");
        } finally { TryDeleteDir(root); }
    }

    public static async Task RunStreamingToolsAsync()
    {
        await CheckDirectoryThreadAsync();
        await InterruptedTurnAsync(cancel: false);
        await InterruptedTurnAsync(cancel: true);
    }

    private static async Task CheckDirectoryThreadAsync()
    {
        var root = CreateTempDirectory("directory-thread");
        try {
            var workspace = new FakeWorkspaceBridge(root, root, null, null);
            using var runtime = new PclAgentRuntime(new DirectoryProbe(), new LauncherAgentHostBridges {
                Workspace = workspace
            }, new SessionScopedApprovalGate());
            var session = await runtime.CreateSessionAsync();
            var threads = new System.Collections.Concurrent.ConcurrentBag<int>();
            workspace.SnapshotRequested = () => threads.Add(Environment.CurrentManagedThreadId);
            int consumer = -1;
            // Drive each MoveNext from one dedicated thread, as a UI dispatcher does.
            await Task.Factory.StartNew(() => {
                consumer = Environment.CurrentManagedThreadId;
                var updates = session.RunStreamingAsync("scan").GetAsyncEnumerator();
                try { while (updates.MoveNextAsync().AsTask().GetAwaiter().GetResult()) { } }
                finally { updates.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(!threads.IsEmpty && !threads.Contains(consumer),
                $"Directory access ran on the stream consumer. Consumer={consumer}, snapshot threads={string.Join(",", threads)}");
        } finally { TryDeleteDir(root); }
    }

    private sealed class DirectoryProbe : IChatClient
    {
        int count;
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            if (++count == 1) {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "progress");
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("probe", "fs_grep",
                    new Dictionary<string, object?> { ["pattern"] = "fixture" })]) { FinishReason = ChatFinishReason.ToolCalls };
            } else yield return new ChatResponseUpdate(ChatRole.Assistant, "done") { FinishReason = ChatFinishReason.Stop };
        }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task InterruptedTurnAsync(bool cancel)
    {
        var root = CreateTempDirectory("streaming-tools");
        try
        {
            using var cts = new CancellationTokenSource();
            using var handler = new ToolStreamHandler(cancel ? cts : null);
            using var http = new HttpClient(handler);
            var client = new OpenAI.OpenAIClient(new ApiKeyCredential("fixture"), new OpenAI.OpenAIClientOptions {
                Endpoint = new Uri("https://example.invalid/v1"), Transport = new HttpClientPipelineTransport(http)
            }).GetChatClient("deepseek-flash").AsIChatClient();
            using var runtime = new PclAgentRuntime(client, new LauncherAgentHostBridges {
                Workspace = new FakeWorkspaceBridge(root, root, null, null),
                Settings = new FakeSettingsBridge(LauncherShellKind.GlassWorkbench)
            }, new SessionScopedApprovalGate(), new PclAgentOptions { ReasoningEffort = AgentReasoningEffortLevel.Max });
            var session = await runtime.CreateSessionAsync();
            long? reported = null;
            var sequence = new List<string>();
            async Task<string> Turn(string text, CancellationToken token = default) {
                var output = new StringBuilder();
                var input = new ChatMessage(ChatRole.User, text);
                if (text == "another turn") input.Contents.Add(new DataContent(new byte[] {137,80,78,71,13,10,26,10}, "image/png"));
                await foreach (var update in session.RunStreamingAsync(input, token)) {
                    output.Append(update.Text);
                    foreach (var part in update.Contents) {
                        if (part is TextContent { Text.Length: > 0 } visible) sequence.Add(visible.Text);
                        else if (part is FunctionCallContent call) sequence.Add(call.Name);
                    }
                    foreach (var part in update.Contents.OfType<UsageContent>()) reported = part.Details.TotalTokenCount;
                    await session.GetPendingSteeringMessagesAsync();
                }

                return output.ToString();
            }
            try {
                await Turn("fixture", cts.Token);
                throw new InvalidOperationException("Expected interrupted follow-up.");
            } catch (NullReferenceException error) when (!cancel && error.Message == "fixture interrupted after tools") { }
            catch (OperationCanceledException) when (cancel && cts.IsCancellationRequested) { }
            Assert.False(session.IsRunning, "Failed turn left the session busy.");
            Assert.True(sequence.Take(2).SequenceEqual(new[] { "Checking settings.", "settings_search" }),
                "Visible progress must precede its tool calls.");

            Assert.Contains("done", await Turn("continue"), "Recovery failed after a tool batch.");
            Assert.True(reported == 32000, "Streaming provider usage must reach the composer.");
            Assert.Contains("done", await Turn("another turn"), "Repaired history did not persist.");
            Assert.True(!session.CompactedLastTurn && reported == 813199, "Compacted too early.");
            long before = session.EstimateHistoryTokens();
            await Turn("last turn");
            Assert.True(session.CompactedLastTurn && reported == 813200 && session.EstimateHistoryTokens() < before,
                "Expected compaction exactly at 95%.");
            await Turn("after compaction");
            Assert.True(session.EstimateHistoryTokens() > 0, "No usage fallback for a populated session.");
            Assert.Equal(6, handler.Requests, "A tool request was replayed automatically.");
        }
        finally { TryDeleteDir(root); }
    }

    private sealed class ToolStreamHandler(CancellationTokenSource? cancel) : HttpMessageHandler
    {
        int step;
        public int Requests => step;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            step++;
            if (step == 4) Assert.True(messages.Any(m => m.GetProperty("role").GetString() == "user" &&
                m.ToString().Contains("another turn") && m.ToString().Contains("data:image/png;base64,")), "New image turn lost in transport.");
            if (step == 5) Assert.True(messages.Any(m => m.ToString().Contains("last turn")), "Repeated a stale turn.");
            if (step == 6) {
                Assert.True(messages.Any(m => m.ToString().Contains("last turn")) &&
                    messages.Any(m => m.ToString().Contains("after compaction")), "Lost the newest messages.");
                Assert.False(messages.Any(m => m.GetProperty("role").GetString() == "tool" ||
                    m.TryGetProperty("tool_calls", out _)), "Stale tool payloads survived compaction.");
            }
            if (step is >= 2 and <= 5) {
                int call = Array.FindIndex(messages, m => m.TryGetProperty("tool_calls", out var calls) && calls.GetArrayLength() > 0);
                Assert.True(call >= 0, "Prior tool request lost.");
                var returned = messages.Skip(call + 1).TakeWhile(m => m.GetProperty("role").GetString() == "tool").ToArray();
                Assert.Equal(6, returned.Length, "Incomplete tool batch before follow-up");
                Assert.True(returned.Select(m => m.GetProperty("tool_call_id").GetString()).Order().SequenceEqual(
                    Enumerable.Range(0,6).Select(i => "call_" + i)), "Tool call IDs no longer match.");
                Assert.True(returned.Any(m => m.ToString().Contains("VersionRamType")), "Actual tool output lost.");
                if (step == 2) {
                    cancel?.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new NullReferenceException("fixture interrupted after tools");
                }
            }
            var s = new StringBuilder();
            void Send(object delta, string? finish = null) {
                var item = new { id="chat-"+step, @object="chat.completion.chunk", created=1800000000,model="deepseek-flash",
                    choices = new[] {new { index=0, delta, finish_reason=finish }}};
                s.Append("data: ").Append(JsonSerializer.Serialize(item)).Append("\n\n");
            }
            Send(new { role="assistant",content="",reasoning_content="checking" });
            if (step == 1) {
                Send(new { content = "Checking settings." });
                for (int i=0;i<6;i++) {
                    var name = i == 3 ? "fs_list" : "settings_search";
                    Send(new { tool_calls = new[]{new {index=i,id="call_"+i,type="function",function=new{name,arguments=""}}}});
                    Send(new { tool_calls = new[]{new {index=i,function=new{arguments=i==3?"{}":"{\"query\":\"内存\"}"}}}});
                }
                Send(new {}, "tool_calls");
            } else {
                Send(new {content="done"});
                Send(new {}, "stop");
                int used = step switch { 4 => 813199, 5 => 813200, _ => 32000 };
                s.Append("data: ").Append(JsonSerializer.Serialize(new {
                    id = "chat-" + step, @object = "chat.completion.chunk", created = 1800000000,
                    model = "deepseek-flash", choices = Array.Empty<object>(),
                    usage = new { prompt_tokens = used - 120, completion_tokens = 120, total_tokens = used }
                })).Append("\n\n");
            }
            s.Append("data: [DONE]\n\n");
            return new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent(s.ToString(), Encoding.UTF8,"text/event-stream")};
        }
    }
}
