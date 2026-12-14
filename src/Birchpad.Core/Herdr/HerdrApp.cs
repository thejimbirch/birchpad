using System.Text.Json.Nodes;

using Birchpad.Core.Mac;

namespace Birchpad.Core.Herdr;

/// <summary>
/// The standalone Herdr app, which runs its terminals in herdr-core (<c>hc</c>) and shows them in a window.
/// Terminals are read and typed into through hc's JSON-RPC socket; spaces, tabs, and focus go through the window's socket.
/// A pane's ID here is its hc terminal address, such as <c>t7</c>, which both sockets accept.
/// </summary>
public sealed class HerdrApp(string coreSocket, string windowSocket)
{
    // hc waits for a few seconds of quiet before it types, so its replies can take that long.
    private static readonly TimeSpan CoreTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(5);

    private int nextId;

    public string CoreSocket { get; } = coreSocket;

    public string WindowSocket { get; } = windowSocket;

    /// <summary>The sockets of the default hc session and app home, honoring <c>HC_SOCKET</c>, <c>HC_SESSION</c>, and <c>HERDR_APP_HOME</c>.</summary>
    public static HerdrApp FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var core = Environment.GetEnvironmentVariable("HC_SOCKET");
        if (string.IsNullOrEmpty(core))
        {
            var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } s ? s : Path.Combine(home, ".local", "state");
            var session = Environment.GetEnvironmentVariable("HC_SESSION") is { Length: > 0 } n ? n : "default";
            core = Path.Combine(state, "herdr-core", session, session + ".sock");
        }

        var appHome = Environment.GetEnvironmentVariable("HERDR_APP_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".config", "herdr-app");
        return new HerdrApp(core, Path.Combine(appHome, "herdr-app.sock"));
    }

    /// <summary>True when herdr-core answers; the window may still be closed.</summary>
    public bool Answers() => HerdrClient.Answers(this.CoreSocket);

    /// <summary>Calls an hc method and returns its <c>result</c>.</summary>
    public JsonNode? Core(string method, JsonObject? parameters = null)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref this.nextId),
            ["method"] = method,
            ["params"] = parameters ?? new JsonObject(),
        };
        var reply = Exchange(this.CoreSocket, request, CoreTimeout, "herdr-core");
        if (reply?["error"] is JsonObject error)
        {
            var kind = error["data"]?["kind"] is JsonValue k && k.TryGetValue<string>(out var text) ? text : "error";
            throw new HerdrException(kind, error["message"]?.ToString() ?? "herdr-core error");
        }

        return reply?["result"];
    }

    /// <summary>Runs one of the window's commands (<c>herdr-app commands</c>) and returns its reply.</summary>
    public JsonNode? Window(string command, JsonObject? args = null) =>
        this.WindowRequest(new JsonObject { ["do"] = command, ["args"] = args ?? new JsonObject() });

    private JsonNode? WindowRequest(JsonObject request)
    {
        var reply = Exchange(this.WindowSocket, request, WindowTimeout, "the Herdr window");
        if (reply?["error"] is JsonValue error)
        {
            throw new HerdrException("app_error", error.ToString());
        }

        return reply;
    }

    private static JsonNode? Exchange(string path, JsonObject request, TimeSpan timeout, string what)
    {
        try
        {
            return JsonNode.Parse(HerdrClient.Exchange(path, request.ToJsonString(), timeout));
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or TimeoutException)
        {
            throw new HerdrException("unreachable", $"{what} at {path}: {ex.Message}");
        }
    }

    public HerdrSnapshot Snapshot()
    {
        var terminals = this.Core("terminal.list");
        JsonNode? layout = null;
        JsonNode? status = null;
        try
        {
            layout = this.WindowRequest(new JsonObject { ["ls"] = new JsonObject() });
            status = this.WindowRequest(new JsonObject { ["status"] = new JsonObject() });
        }
        catch (HerdrException)
        {
            // The window is closed; its terminals still run, so agents are listed from hc's labels alone.
        }

        return ParseSnapshot(terminals, layout, status);
    }

    /// <summary>
    /// Builds a snapshot from hc's <c>terminal.list</c> result and the window's <c>ls</c> and <c>status</c> replies.
    /// Without the window, spaces and tabs come from the <c>herdr.space</c> and <c>herdr.tab</c> labels hc keeps.
    /// </summary>
    internal static HerdrSnapshot ParseSnapshot(JsonNode? terminalList, JsonNode? layout, JsonNode? status)
    {
        var facts = Items(terminalList?["terminals"])
            .Where(t => Text(t, "state") == "live" && Text(t, "address") is not null)
            .ToDictionary(t => Text(t, "address")!, StringComparer.Ordinal);
        var focusedPane = Text(status, "focused_pane");
        var focusedSpace = Text(status, "space");
        var focusedTab = Text(status, "tab");

        var workspaces = new List<HerdrWorkspace>();
        var tabs = new List<HerdrTab>();
        var panes = new List<HerdrPane>();
        string? focusedTerminal = null;

        if (layout?["spaces"] is JsonArray spaces)
        {
            var spaceNumber = 0;
            foreach (var space in spaces.OfType<JsonObject>())
            {
                var spaceId = Text(space, "id") ?? string.Empty;
                var spaceTabs = Items(space["tabs"]).ToList();
                var firstTab = tabs.Count;
                var tabNumber = 0;
                foreach (var tab in spaceTabs)
                {
                    var tabId = Text(tab, "id") ?? string.Empty;
                    var firstPane = panes.Count;
                    foreach (var entry in Items(tab["terminals"]))
                    {
                        var address = Text(entry, "terminal");
                        if (address is null)
                        {
                            continue;
                        }

                        var focused = Text(entry, "pane") is { } paneId && paneId == focusedPane;
                        if (focused)
                        {
                            focusedTerminal = address;
                        }

                        facts.TryGetValue(address, out var fact);
                        panes.Add(PaneOf(address, spaceId, tabId, focused, fact, Text(entry, "status"), Text(entry, "name")));
                    }

                    tabs.Add(new HerdrTab(tabId, spaceId, ++tabNumber, Text(tab, "name") ?? tabNumber.ToString(), tabId == focusedTab, Worst(panes.Skip(firstPane))));
                }

                var spaceTabsParsed = tabs.Skip(firstTab).ToList();
                var active = spaceTabs.FirstOrDefault(t => Flag(t, "active")) is { } a ? Text(a, "id") ?? string.Empty : string.Empty;
                workspaces.Add(new HerdrWorkspace(
                    spaceId,
                    ++spaceNumber,
                    Text(space, "name") ?? Folder(Text(space, "folder")) ?? spaceNumber.ToString(),
                    spaceId == focusedSpace,
                    spaceTabsParsed.Count,
                    active,
                    Worst(panes.Where(p => p.WorkspaceId == spaceId))));
            }
        }
        else
        {
            foreach (var (address, fact) in facts)
            {
                var labels = fact["labels"] as JsonObject;
                if (Text(labels, "herdr.space") is not { } spaceId)
                {
                    continue;
                }

                var tabId = Text(labels, "herdr.tab") ?? spaceId;
                panes.Add(PaneOf(address, spaceId, tabId, false, fact, null, null));
                if (workspaces.All(w => w.Id != spaceId))
                {
                    var where = Text(labels, "where");
                    var label = where?.Split(" / ")[0] ?? Folder(Text(fact, "cwd")) ?? spaceId;
                    workspaces.Add(new HerdrWorkspace(spaceId, workspaces.Count + 1, label, false, 1, tabId, HerdrStatus.Unknown));
                }

                if (tabs.All(t => t.Id != tabId))
                {
                    tabs.Add(new HerdrTab(tabId, spaceId, tabs.Count(t => t.WorkspaceId == spaceId) + 1, "1", false, HerdrStatus.Unknown));
                }
            }

            workspaces = workspaces.Select(w => w with
            {
                TabCount = tabs.Count(t => t.WorkspaceId == w.Id),
                Status = Worst(panes.Where(p => p.WorkspaceId == w.Id)),
            }).ToList();
            tabs = tabs.Select(t => t with { Status = Worst(panes.Where(p => p.TabId == t.Id)) }).ToList();
        }

        var agents = panes.Where(p => p.Agent is not null).ToList();
        return new HerdrSnapshot(workspaces, tabs, panes, agents, focusedSpace, focusedTerminal);
    }

    // The window's status is preferred: it knows when a finished agent was seen and turns done into idle.
    private static HerdrPane PaneOf(string address, string spaceId, string tabId, bool focused, JsonObject? fact, string? windowStatus, string? name)
    {
        var report = fact?["status"] as JsonObject;
        var foreground = fact?["foreground"] as JsonObject;
        var program = foreground?["argv"] is JsonArray argv && argv.Count > 0 && argv[0] is JsonValue first && first.TryGetValue<string>(out var command)
            ? Path.GetFileName(command)
            : null;
        var agent = report is not null ? AgentKind(Text(report, "app") ?? program) : program is "claude" or "codex" ? program : null;
        var state = agent is null ? HerdrStatus.Unknown : ParseState(windowStatus ?? Text(report, "state"));
        return new HerdrPane(
            address,
            spaceId,
            tabId,
            focused,
            state,
            agent,
            name,
            Text(fact, "title"),
            Text(foreground, "cwd") ?? Text(fact, "cwd"));
    }

    /// <summary>Herdr names agents by the app they report, such as <c>claude-code</c>; the keypad names them by executable.</summary>
    internal static string? AgentKind(string? app) => app switch
    {
        null or "" => null,
        _ when app.StartsWith("claude", StringComparison.OrdinalIgnoreCase) => "claude",
        _ when app.StartsWith("codex", StringComparison.OrdinalIgnoreCase) => "codex",
        _ => app,
    };

    // hc's "error" state is not a prompt, so it gets no approval color.
    private static HerdrStatus ParseState(string? state) => state == "error" ? HerdrStatus.Unknown : HerdrSnapshot.ParseStatus(state);

    private static HerdrStatus Worst(IEnumerable<HerdrPane> panes)
    {
        var states = panes.Where(p => p.Agent is not null).Select(p => p.Status).ToList();
        return states.Contains(HerdrStatus.Blocked) ? HerdrStatus.Blocked
            : states.Contains(HerdrStatus.Done) ? HerdrStatus.Done
            : states.Contains(HerdrStatus.Working) ? HerdrStatus.Working
            : states.Count > 0 ? HerdrStatus.Idle
            : HerdrStatus.Unknown;
    }

    // Shows the pane holding the terminal, switching space and tab as needed.
    public void FocusPane(string terminal) => this.Window("pane.focus", new JsonObject { ["terminal"] = terminal });

    public void FocusTab(string tabId) => this.Window("tab.select", new JsonObject { ["id"] = tabId });

    public void FocusWorkspace(string spaceId) => this.Window("space.select", new JsonObject { ["id"] = spaceId });

    public void FocusDirection(string direction) => this.Window("pane.go", new JsonObject { ["direction"] = direction });

    public void ToggleZoom(string? terminal)
    {
        if (terminal is not null)
        {
            this.FocusPane(terminal);
        }

        this.Window("pane.zoom");
    }

    public void SendKeys(string terminal, IEnumerable<string> keys) =>
        this.Core("terminal.keys", new JsonObject { ["terminal"] = terminal, ["keys"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()) });

    public string? ReadScreen(string terminal) => this.Core("terminal.read", new JsonObject { ["terminal"] = terminal })?["text"]?.GetValue<string>();

    /// <summary>
    /// Types text, then presses Return when <paramref name="submit"/> is set.
    /// hc pastes only with Return, so unsubmitted text is pressed key by key and limited to what <see cref="KeysFor"/> can type.
    /// Like herdr's own send, it types into an agent that waits on a prompt.
    /// </summary>
    public void SendText(string terminal, string text, bool submit)
    {
        if (submit)
        {
            this.Core("terminal.send", new JsonObject { ["terminal"] = terminal, ["text"] = text, ["force"] = true });
            return;
        }

        var keys = KeysFor(text) ?? throw new HerdrException("unsupported_text", $"Herdr app cannot type \"{text}\" without submitting it");
        this.SendKeys(terminal, keys);
    }

    /// <summary>Submits a prompt; hc refuses while the agent waits on a prompt, as herdr does.</summary>
    public void Prompt(string terminal, string text) =>
        this.Core("terminal.send", new JsonObject { ["terminal"] = terminal, ["text"] = text });

    /// <summary>
    /// hc key names for typing <paramref name="text"/>, or null when a character has none.
    /// hc presses unshifted US keys and shifted letters only, so <c>?</c>, <c>:</c>, and accented letters cannot be typed.
    /// </summary>
    internal static IReadOnlyList<string>? KeysFor(string text)
    {
        var keys = new List<string>(text.Length);
        foreach (var c in text)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' || "/-.,'=;[]`\\".Contains(c))
            {
                keys.Add(c.ToString());
            }
            else if (c is >= 'A' and <= 'Z')
            {
                keys.Add("shift+" + char.ToLowerInvariant(c));
            }
            else if (c == ' ')
            {
                keys.Add("space");
            }
            else
            {
                return null;
            }
        }

        return keys;
    }

    /// <summary>Opens a terminal right of or below a pane (the focused one when null) and returns its address.</summary>
    public string? Split(string? terminal, string direction, string? cwd)
    {
        if (terminal is not null)
        {
            this.FocusPane(terminal);
        }

        var args = new JsonObject { ["place"] = direction };
        if (cwd is not null)
        {
            args["folder"] = cwd;
        }

        return Text(this.Window("terminal.open", args), "terminal");
    }

    public void NewTab(string? spaceId, string? cwd)
    {
        var args = new JsonObject();
        if (spaceId is not null)
        {
            args["space"] = spaceId;
        }

        if (cwd is not null)
        {
            args["folder"] = cwd;
        }

        this.Window("tab.new", args);
    }

    public string? NewWorkspace(string? cwd, string? name = null)
    {
        var args = new JsonObject();
        if (cwd is not null)
        {
            args["folder"] = cwd;
        }

        if (name is not null)
        {
            args["name"] = name;
        }

        return Text(this.Window("space.new", args), "terminal");
    }

    /// <summary>Starts an agent in a shell terminal by typing its command.</summary>
    public void StartAgent(string kind, string terminal) =>
        this.Core("terminal.send", new JsonObject { ["terminal"] = terminal, ["text"] = kind });

    /// <summary>The Git worktrees of the folder a space's agents work in, read with <c>git worktree list</c>.</summary>
    public IReadOnlyList<HerdrWorktree> Worktrees(string spaceId)
    {
        var snapshot = this.Snapshot();
        var cwd = snapshot.Panes.Where(p => p.WorkspaceId == spaceId && p.Cwd is not null)
            .OrderByDescending(p => p.Focused)
            .Select(p => p.Cwd)
            .FirstOrDefault()
            ?? throw new HerdrException("no_folder", "the space has no terminal folder");
        var result = ProcessRunner.Run("/usr/bin/git", ["-C", cwd, "worktree", "list", "--porcelain"], TimeSpan.FromSeconds(5));
        if (result.ExitCode != 0)
        {
            throw new HerdrException("not_git", result.Error.Trim());
        }

        return ParseWorktrees(result.Output, snapshot);
    }

    /// <summary>
    /// Reads <c>git worktree list --porcelain</c>; a worktree is open in the space whose terminal works in it,
    /// matched to the deepest worktree holding the terminal's folder, so one nested in the main checkout stays apart.
    /// </summary>
    internal static IReadOnlyList<HerdrWorktree> ParseWorktrees(string porcelain, HerdrSnapshot snapshot)
    {
        var trees = new List<(string Path, string? Branch)>();
        foreach (var block in porcelain.Replace("\r", string.Empty).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            var path = lines.FirstOrDefault(l => l.StartsWith("worktree ", StringComparison.Ordinal))?["worktree ".Length..];
            if (!string.IsNullOrEmpty(path) && !lines.Contains("bare"))
            {
                var branch = lines.FirstOrDefault(l => l.StartsWith("branch ", StringComparison.Ordinal))?["branch ".Length..];
                trees.Add((path, branch?.Replace("refs/heads/", string.Empty)));
            }
        }

        var openIn = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pane in snapshot.Panes.OrderByDescending(p => p.Focused))
        {
            var holder = trees.Where(t => pane.Cwd is { } c && (c == t.Path || c.StartsWith(t.Path + "/", StringComparison.Ordinal)))
                .OrderByDescending(t => t.Path.Length)
                .Select(t => t.Path)
                .FirstOrDefault();
            if (holder is not null)
            {
                openIn.TryAdd(holder, pane.WorkspaceId);
            }
        }

        return trees.Select((t, i) => new HerdrWorktree(t.Path, t.Branch, Folder(t.Path) ?? t.Path, i > 0, openIn.GetValueOrDefault(t.Path))).ToList();
    }

    /// <summary>Shows the space a worktree is open in, or opens a space in it.</summary>
    public void OpenWorktree(string path)
    {
        var snapshot = this.Snapshot();
        var open = ParseWorktrees($"worktree {path}\n", snapshot).FirstOrDefault()?.OpenWorkspaceId;
        if (open is not null)
        {
            this.FocusWorkspace(open);
        }
        else
        {
            this.NewWorkspace(path, Folder(path));
        }
    }

    private static string? Folder(string? path) =>
        string.IsNullOrEmpty(path) ? null : Path.GetFileName(path.TrimEnd('/')) is { Length: > 0 } name ? name : null;

    private static IEnumerable<JsonObject> Items(JsonNode? array) =>
        array is JsonArray a ? a.OfType<JsonObject>() : [];

    private static string? Text(JsonNode? o, string key) =>
        o is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool Flag(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
