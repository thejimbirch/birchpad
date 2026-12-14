using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using Birchpad.Core.Herdr;

namespace Birchpad.Core.Tests;

public sealed class HerdrAppTests : IDisposable
{
    // Trimmed from a live herdr-core 1.3 terminal.list: a shell, a working Claude Code, a finished one, and one whose claude exited.
    private const string Terminals = """
        {"terminals":[
          {"address":"t4","state":"live","cwd":"/Users/me","title":"me@mac:~/site","status":null,
           "foreground":{"argv":["/bin/zsh","-l"],"cwd":"/Users/me/site","name":"zsh","pid":1},
           "labels":{"herdr.space":"spA","herdr.tab":"tbA","where":"site / 1"}},
          {"address":"t1m","state":"live","cwd":"/Users/me/logi","title":"Fix keys","status":{"app":"claude-code","state":"working","msg":"Running"},
           "foreground":{"argv":["claude"],"cwd":"/Users/me/logi","name":"2.1.347","pid":2},
           "labels":{"herdr.space":"spB","herdr.tab":"tbB","where":"logi / 1"}},
          {"address":"t1g","state":"live","cwd":"/Users/me/site","title":"upgrade","status":{"app":"claude-code","state":"done"},
           "foreground":{"argv":["claude"],"cwd":"/Users/me/site","name":"2.1.346","pid":3},
           "labels":{"herdr.space":"spA","herdr.tab":"tbA","where":"site / 1"}},
          {"address":"t8","state":"live","cwd":"/Users/me/old","title":"me@mac","status":null,
           "foreground":{"argv":["/bin/zsh"],"cwd":"/Users/me/old","name":"zsh","pid":4},
           "labels":{"herdr.space":"spB","herdr.tab":"tbB2","where":"logi / 2"}},
          {"address":"t9","state":"finished","cwd":"/Users/me","status":null,"foreground":null,"labels":{}}]}
        """;

    // The window's ls: it remembers the last app a terminal ran, and reports a seen agent as idle.
    private const string Layout = """
        {"spaces":[
          {"id":"spA","name":"site","folder":"/Users/me","active":false,"tabs":[
            {"id":"tbA","name":"1","active":true,"settled":false,"terminals":[
              {"terminal":"t4","pane":"pA1","status":null,"app":null,"name":null,"sub_agents":[]},
              {"terminal":"t1g","pane":"pA2","status":"idle","app":"claude-code","name":null,"sub_agents":[]}]}]},
          {"id":"spB","name":"logi","folder":"/Users/me/logi","active":true,"tabs":[
            {"id":"tbB","name":"1","active":true,"settled":false,"terminals":[
              {"terminal":"t1m","pane":"pB1","status":"working","app":"claude-code","name":"fixer","sub_agents":[]}]},
            {"id":"tbB2","name":"notes","active":false,"settled":false,"terminals":[
              {"terminal":"t8","pane":"pB2","status":null,"app":"claude-code","name":null,"sub_agents":[]}]}]}]}
        """;

    private const string Status = """{"space":"spB","tab":"tbB","focused_pane":"pB1","agent":"t1m","overlays":[],"errors":[]}""";

    private readonly string directory = Path.Combine("/tmp", "bp-happ-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(this.directory))
        {
            Directory.Delete(this.directory, recursive: true);
        }
    }

    [Fact]
    public void ReadsSpacesTabsAndAgentsFromTheWindow()
    {
        var snapshot = HerdrApp.ParseSnapshot(JsonNode.Parse(Terminals), JsonNode.Parse(Layout), JsonNode.Parse(Status));

        Assert.Equal(["site", "logi"], snapshot.Workspaces.Select(w => w.Label));
        Assert.Equal([1, 2], snapshot.Workspaces.Select(w => w.Number));
        Assert.True(snapshot.Workspaces[1].Focused);
        Assert.Equal(2, snapshot.Workspaces[1].TabCount);
        Assert.Equal("tbB", snapshot.Workspaces[1].ActiveTabId);
        Assert.Equal(["1", "1", "notes"], snapshot.Tabs.Select(t => t.Label));
        Assert.Equal(4, snapshot.Panes.Count);
        Assert.Equal("t1m", snapshot.FocusedPaneId);
        Assert.Equal("spB", snapshot.FocusedWorkspaceId);

        // A shell whose claude exited is no agent, though the window still names its last app.
        Assert.Equal(["t1g", "t1m"], snapshot.Agents.Select(a => a.Id));
        var finished = snapshot.Agents[0];
        Assert.Equal("claude", finished.Agent);
        Assert.Equal(HerdrStatus.Idle, finished.Status);
        Assert.Equal("/Users/me/site", finished.Cwd);
        var working = snapshot.Agents[1];
        Assert.Equal(HerdrStatus.Working, working.Status);
        Assert.Equal("fixer", working.Name);
        Assert.Equal("Fix keys", working.Title);
        Assert.Equal(HerdrStatus.Working, snapshot.Workspaces[1].Status);
        Assert.Equal(HerdrStatus.Unknown, snapshot.Tabs[2].Status);
    }

    [Fact]
    public void ListsAgentsFromLabelsWhileTheWindowIsClosed()
    {
        var snapshot = HerdrApp.ParseSnapshot(JsonNode.Parse(Terminals), null, null);

        Assert.Equal(["logi", "site"], snapshot.Workspaces.Select(w => w.Label).Order());
        Assert.Equal(2, snapshot.Workspaces.Single(w => w.Id == "spB").TabCount);
        Assert.Null(snapshot.FocusedPaneId);

        // Without the window, hc's own state stands: finished and not marked seen.
        Assert.Equal(HerdrStatus.Done, snapshot.Agents.Single(a => a.Id == "t1g").Status);
        Assert.Equal(HerdrStatus.Done, snapshot.Workspaces.Single(w => w.Id == "spA").Status);
    }

    [Theory]
    [InlineData("claude-code", "claude")]
    [InlineData("codex", "codex")]
    [InlineData("Codex CLI", "codex")]
    [InlineData("pi", "pi")]
    [InlineData(null, null)]
    public void NamesAgentsByExecutable(string? app, string? kind) => Assert.Equal(kind, HerdrApp.AgentKind(app));

    [Fact]
    public void TypesOnlyTextHcHasKeysFor()
    {
        Assert.Equal(["/", "m", "o", "d", "e", "l", "space"], HerdrApp.KeysFor("/model "));
        Assert.Equal(["shift+r", "e", "-", "1"], HerdrApp.KeysFor("Re-1"));
        Assert.Null(HerdrApp.KeysFor("/plugin:run"));
        Assert.Null(HerdrApp.KeysFor("why?"));
        Assert.Null(HerdrApp.KeysFor("café"));
    }

    [Fact]
    public void FindsWhereEachWorktreeIsOpen()
    {
        const string porcelain = "worktree /src/app\nHEAD abc\nbranch refs/heads/main\n\n"
            + "worktree /src/app/.worktrees/fix\nHEAD def\nbranch refs/heads/fix-login\n\n"
            + "worktree /src/app-docs\nHEAD 123\ndetached\n";
        var snapshot = HerdrSnapshot.Empty with
        {
            Panes =
            [
                new HerdrPane("t1", "spMain", "tb1", false, HerdrStatus.Unknown, null, null, null, "/src/app/lib"),
                new HerdrPane("t2", "spFix", "tb2", false, HerdrStatus.Unknown, "claude", null, null, "/src/app/.worktrees/fix"),
            ],
        };

        var trees = HerdrApp.ParseWorktrees(porcelain, snapshot);

        Assert.Equal(["app", "fix", "app-docs"], trees.Select(t => t.Label));
        Assert.Equal(["main", "fix-login", null], trees.Select(t => t.Branch));
        Assert.Equal([false, true, true], trees.Select(t => t.IsLinked));
        Assert.Equal(["spMain", "spFix", null], trees.Select(t => t.OpenWorkspaceId));
    }

    [Fact]
    public void FallsBackToTheHerdrAppWindow()
    {
        const string ps = "    1     0 /sbin/launchd\n"
            + "20717     1 /Applications/Herdr.app/Contents/MacOS/Herdr\n"
            + "24074 20869 /Users/me/.local/share/herdr-core/active/Herdr Core.app/Contents/MacOS/herdr-core\n";

        Assert.Equal("/Applications/Herdr.app", HerdrTerminal.FindHostApp(ps));
    }

    [Fact]
    public void ClientUsesTheAppWhenNoMultiplexerRuns()
    {
        Directory.CreateDirectory(this.directory);
        var requests = new List<JsonNode>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var core = Serve(Path.Combine(this.directory, "core.sock"), requests, stop.Token, request =>
            request["method"]!.GetValue<string>() switch
            {
                "terminal.list" => $$$"""{"jsonrpc":"2.0","id":{{{request["id"]}}},"result":""" + Terminals.ReplaceLineEndings(" ") + "}",
                _ => $$$"""{"jsonrpc":"2.0","id":{{{request["id"]}}},"error":{"code":-32000,"message":"t99 not found","data":{"kind":"not_found"}""" + "}}",
            });
        var window = Serve(Path.Combine(this.directory, "app.sock"), requests, stop.Token, request =>
            request["ls"] is not null ? Layout.ReplaceLineEndings(" ")
            : request["status"] is not null ? Status
            : """{"ok":true}""");

        var app = new HerdrApp(Path.Combine(this.directory, "core.sock"), Path.Combine(this.directory, "app.sock"));
        var client = new HerdrClient(configDirectory: Path.Combine(this.directory, "none"), app: app);
        var isApp = client.IsApp;
        var snapshot = client.Snapshot();
        client.FocusPane("t1m");
        var error = Assert.Throws<HerdrException>(() => client.SendKeys("t99", "esc"));
        stop.Cancel();
        Task.WaitAll([core, window], TimeSpan.FromSeconds(5));

        Assert.True(isApp);
        Assert.Equal(2, snapshot.Agents.Count);
        Assert.Equal("not_found", error.Code);
        lock (requests)
        {
            var focus = requests.Single(r => r["do"] is not null);
            Assert.Equal("pane.focus", focus["do"]!.GetValue<string>());
            Assert.Equal("t1m", focus["args"]!["terminal"]!.GetValue<string>());
            var keys = requests.Single(r => r["method"]?.GetValue<string>() == "terminal.keys");
            Assert.Equal(["esc"], keys["params"]!["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
        }
    }

    // Answers each connection with one line; the socket probe sends nothing.
    private static Task Serve(string path, List<JsonNode> requests, CancellationToken stop, Func<JsonNode, string> reply)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(8);
        return Task.Run(async () =>
        {
            using (listener)
            {
                while (!stop.IsCancellationRequested)
                {
                    Socket connection;
                    try
                    {
                        connection = await listener.AcceptAsync(stop);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                    {
                        return;
                    }

                    using (connection)
                    {
                        var buffer = new byte[65536];
                        int read;
                        try
                        {
                            read = connection.Receive(buffer);
                        }
                        catch (SocketException)
                        {
                            continue;
                        }

                        if (read == 0)
                        {
                            continue;
                        }

                        var request = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, read).Trim())!;
                        lock (requests)
                        {
                            requests.Add(request);
                        }

                        connection.Send(Encoding.UTF8.GetBytes(reply(request) + "\n"));
                    }
                }
            }
        });
    }
}
