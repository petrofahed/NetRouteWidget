using Microsoft.Extensions.Time.Testing;

namespace NetRoute.Core.Tests;

public class SmartRoutingControllerTests
{
    // One domain-only item: its rule is route.rules index 3 (0 sniff, 1 hijack-dns, 2 private).
    static readonly IReadOnlyList<RuleItem> Catalog = [new("youtube", "video", "Video", "YouTube", [], ["youtube.com"], true)];
    const string MatchYouTube = "+0300 2026-10-02 16:50:47 DEBUG [42 1ms] router: match[3] domain_suffix=youtube.com => route(only-home)";
    const string FailLanOnly = "+0300 2026-10-02 16:50:52 ERROR [42 5.0s] connection: open connection to 1.2.3.4:443 using outbound/selector[only-home]: dial tcp 1.2.3.4:443: i/o timeout";

    readonly FakeSingBoxHost _host = new();
    readonly FakeSingBoxApi _api = new();
    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 2, 9, 0, 0, TimeSpan.Zero));
    readonly List<IReadOnlyList<string>> _popups = new();
    readonly List<string> _notes = new();
    readonly List<string> _logs = new();

    static readonly IReadOnlyList<RuleItem> V4Catalog =
    [
        new("youtube", "video", "Video", "YouTube", [], ["youtube.com"], true),
        new("claude", "ai", "AI", "Claude", ["claude.exe"], ["claude.ai"], true, RouteExit.Phone),
        new("vscode-updates", "upd", "Updates", "VS Code updates", [], ["update.code.visualstudio.com"], true, RouteExit.Lan, CarveOut: true),
    ];

    SmartRoutingController Create(Func<int>? freePort = null, IAdapterCounters? counters = null, UsageSnapshot? restored = null,
                                  IReadOnlyList<RuleItem>? catalog = null, ITrafficSource? traffic = null, bool watched = true,
                                  Func<IReadOnlyList<System.Net.IPNetwork>>? usedSubnets = null)
    {
        var c = new SmartRoutingController(catalog ?? Catalog, _host, (_, _) => _api, freePort ?? (() => 40000), restored, _logs.Add, _time, counters, traffic, usedSubnets);
        c.WaitingDetected += target => _popups.Add(target.Names);
        _api.Host = _host;
        c.Notify += _notes.Add;
        c.SetUsageWatched(watched);
        return c;
    }

    static WaitingTarget Request(SmartRoutingController controller, RuleTarget target, ConnectionId? main = null)
    {
        var request = controller.Status.Targets.Single(item => item.Target == target);
        return main is { } id ? request with { Main = id } : request;
    }

    static AppSettings On(bool enabled = true) => new() { SmartRouting = new SmartRoutingSettings { Enabled = enabled } };

    [Fact]
    public async Task Use_main_rebuilds_actual_membership_before_acknowledging_phone_permission()
    {
        var c = Create();
        _api.Host = _host;
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));

        Assert.Equal(2, _host.Starts.Count);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.Contains("phone", home.GetProperty("outbounds").EnumerateArray().Select(node => node.GetString()));
        Assert.Equal("phone", home.GetProperty("default").GetString());
        Assert.True(c.Status.Targets.Single(target => target.Target == RuleTarget.Home).UsingMain);
        Assert.False(await _api.SelectAsync("only-wifi", "phone")); // actual config, not an unconditional-success fake
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_or_not_used_lan_cannot_survive_through_a_cached_or_running_binding(bool notUsed)
    {
        var c = Create();
        await c.ApplyAsync(Net(), OnWithSavedLan("Ethernet"));
        var net = Net() with
        {
            Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan()],
                new AdapterOverrides(null, notUsed ? AdapterOverrides.NotUsed : null), [ConnectionId.Lan]),
        };
        await c.ApplyAsync(net, OnWithSavedLan("Ethernet"));
        Assert.Equal(2, _host.Starts.Count);
        Assert.DoesNotContain("\"bind_interface\": \"Ethernet\"", _host.Starts.Last());
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Theory]
    [InlineData(RoutingMode.Lan, ConnectionId.Lan)]
    [InlineData(RoutingMode.Wifi, ConnectionId.Wifi)]
    public async Task Nonmetered_current_path_runs_without_any_phone(RoutingMode mode, ConnectionId expected)
    {
        var c = Create();
        var net = Net(mode, phone: false, wifi: true, carrier: expected)
            .WithLatency(ConnectionId.Wifi, 20);
        await c.ApplyAsync(net, On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(expected, c.Status.DefaultExit);
        Assert.Equal(expected, c.Status.Profile);
    }

    [Fact]
    public async Task No_physical_current_path_pauses_and_does_not_infer_the_tun_as_phone()
    {
        var c = Create();
        await c.ApplyAsync(Net(phone: false, lan: false) with { ActivePath = InternetPath.Phone }, On());
        Assert.Equal(SmartState.Unavailable, c.Status.State);
        Assert.Empty(_host.Starts);
    }

    static System.Text.Json.JsonElement Selector(string json, string tag) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("outbounds").EnumerateArray()
            .Single(node => node.GetProperty("tag").GetString() == tag).Clone();

    [Fact]
    public async Task A_wifi_grant_does_not_become_mobile_permission_on_a_same_profile_automatic_heal()
    {
        var c = Create();
        var net = Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Wifi, lanMs: null).WithLatency(ConnectionId.Wifi, null);
        await c.ApplyAsync(net, On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Wifi));
        Assert.Equal(2, _host.Starts.Count); // pending explicit grant was compiled, not silently ignored
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
        Assert.Equal("unavailable", Selector(_host.Starts.Last(), "only-home").GetProperty("default").GetString());
        await c.ApplyAsync(net with { Carrier = ConnectionId.Phone, HealTarget = ConnectionId.Phone }, On());
        var home = Selector(_host.Starts.Last(), "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
        Assert.Equal("unavailable", home.GetProperty("default").GetString());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Wifi)); // old popup cannot grant on the new main
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
    }

    [Fact]
    public async Task Automatic_mode_fallback_after_turning_home_off_does_not_grant_phone_to_home_rules()
    {
        var c = Create();
        await c.ApplyAsync(Net(RoutingMode.Lan), On());
        var settings = On() with { TurnedOff = [ConnectionId.Lan] };
        var net = Net(RoutingMode.Phone) with
        {
            Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan()], AdapterOverrides.None, [ConnectionId.Lan]),
        };
        await c.ApplyAsync(net, settings);
        var home = Selector(_host.Starts.Last(), "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
        Assert.Equal("unavailable", home.GetProperty("default").GetString());
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
    }

    [Fact]
    public async Task Unchanged_membership_failed_selection_retries_without_advancing_applied_state()
    {
        var c = Create();
        var healthy = Net(wifi: true).WithLatency(ConnectionId.Wifi, 20);
        await c.ApplyAsync(healthy, On());
        _api.SelectResult = false;
        var fallback = healthy.WithLatency(ConnectionId.Lan, null);
        await c.ApplyAsync(fallback, On());
        Assert.Single(_api.Selects, select => select == ("only-home", "wifi"));
        _api.SelectResult = true;
        await c.ApplyAsync(fallback, On());
        Assert.Equal(2, _api.Selects.Count(select => select == ("only-home", "wifi")));
        Assert.Single(_host.Starts);
        Assert.Empty(_notes);
    }

    [Fact]
    public async Task Target_failures_and_keep_waiting_are_independent_and_stale_main_clicks_do_nothing()
    {
        var c = Create(catalog: []);
        var settings = On() with { SmartRouting = new SmartRoutingSettings { Enabled = true }
            .WithUserRule(ConnectionId.Phone, new(UserRuleType.App, "lan.exe", Exit: ConnectionId.Lan))
            .WithUserRule(ConnectionId.Phone, new(UserRuleType.App, "wifi.exe", Exit: ConnectionId.Wifi)) };
        var net = Net(wifi: true, lanMs: null).WithLatency(ConnectionId.Wifi, null);
        await c.ApplyAsync(net, settings);
        await c.KeepWaitingAsync(Request(c, RuleTarget.Lan));
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ProcessLineAsync(MatchYouTube.Replace("only-home", "only-lan"));
        await c.ProcessLineAsync(FailLanOnly.Replace("only-home", "only-lan"));
        await c.ProcessLineAsync(MatchYouTube.Replace("match[3]", "match[4]").Replace("[42", "[43").Replace("only-home", "only-wifi"));
        await c.ProcessLineAsync(FailLanOnly.Replace("[42", "[43").Replace("only-home", "only-wifi"));
        Assert.Equal(["lan.exe"], c.Status.Targets.Single(target => target.Target == RuleTarget.Lan).Names);
        Assert.Equal(["wifi.exe"], c.Status.Targets.Single(target => target.Target == RuleTarget.Wifi).Names);
        Assert.Equal(["wifi.exe"], Assert.Single(_popups));
        await c.ApplyAsync(net with { Mode = RoutingMode.Lan, Carrier = ConnectionId.Wifi }, settings);
        await c.UseMainAsync(Request(c, RuleTarget.Wifi, ConnectionId.Phone));
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
    }

    [Fact]
    public async Task Literal_target_recovery_requires_its_own_three_consecutive_answers()
    {
        var c = Create(catalog: []);
        var settings = On() with { SmartRouting = new SmartRoutingSettings { Enabled = true }
            .WithUserRule(ConnectionId.Phone, new(UserRuleType.App, "lan.exe", Exit: ConnectionId.Lan)) };
        var down = Net(wifi: true, lanMs: null).WithLatency(ConnectionId.Wifi, null);
        await c.ApplyAsync(down, settings);
        await c.UseMainAsync(Request(c, RuleTarget.Lan, ConnectionId.Phone));
        for (var i = 0; i < 3; i++) await c.ApplyAsync(down.WithLatency(ConnectionId.Wifi, 20), settings);
        Assert.Empty(_notes); // Wi-Fi fallback answering is not "LAN back".
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Lan && target.UsingMain);
        await c.ApplyAsync(down.WithLatency(ConnectionId.Lan, 12), settings);
        await c.ApplyAsync(down, settings); // breaks the consecutive streak
        for (var i = 0; i < 2; i++) await c.ApplyAsync(down.WithLatency(ConnectionId.Lan, 12), settings);
        Assert.Empty(_notes);
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Lan && target.UsingMain);
        await c.ApplyAsync(down.WithLatency(ConnectionId.Lan, 12), settings);
        Assert.Equal(["LAN back — exception traffic restored"], _notes);
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
    }

    [Fact]
    public async Task Failed_stop_of_old_off_lan_binding_is_not_claimed_as_new_applied_routing()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _host.StopThrows = new IOException("cannot stop old binding");
        var off = Net() with { Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan()], AdapterOverrides.None, [ConnectionId.Lan]) };
        var settings = On() with { TurnedOff = [ConnectionId.Lan] };
        await c.ApplyAsync(off, settings);
        Assert.Single(_host.Starts);
        Assert.True(_host.IsRunning);
        Assert.Equal(SmartState.Starting, c.Status.State);
        Assert.False(c.Status.IsActive);
        _host.StopThrows = null;
        await c.ApplyAsync(off, settings);
        Assert.Equal(2, _host.Starts.Count);
        Assert.DoesNotContain("\"bind_interface\": \"Ethernet\"", _host.Starts.Last());
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("main")]
    [InlineData("off")]
    public async Task An_old_action_cannot_grant_after_context_changes_away_and_back(string change)
    {
        var c = Create();
        var settings = On() with { WifiOverrideMac = "AA-BB-CC-00-00-18" };
        var down = Net(wifi: true, lanMs: null, carrier: ConnectionId.Phone).WithLatency(ConnectionId.Wifi, null);
        await c.ApplyAsync(down, settings);
        var old = Request(c, RuleTarget.Home);
        if (change == "profile") await c.ApplyAsync(down with { Mode = RoutingMode.Lan }, settings);
        else if (change == "main") await c.ApplyAsync(down with { Carrier = ConnectionId.Wifi }, settings);
        else await c.ApplyAsync(down with
        {
            Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan(), TestAdapters.Wifi()], settings.Overrides, [ConnectionId.Lan]),
        }, settings with { TurnedOff = [ConnectionId.Lan] });
        await c.ApplyAsync(down, settings);
        var fresh = Request(c, RuleTarget.Home);
        Assert.Equal(old.Target, fresh.Target);
        Assert.Equal(old.Main, fresh.Main);
        Assert.NotEqual(old.Generation, fresh.Generation);
        var starts = _host.Starts.Count;
        await c.UseMainAsync(old);
        Assert.Equal(starts, _host.Starts.Count);
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
        await c.UseMainAsync(fresh);
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
    }

    [Fact]
    public async Task Recovered_then_new_outage_rejects_old_grant_and_keep_waiting_snapshots()
    {
        var c = Create();
        await c.ApplyAsync(Net(lanMs: null), On());
        var old = Request(c, RuleTarget.Home);
        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        Assert.NotEqual(old.Generation, Request(c, RuleTarget.Home).Generation);
        await c.UseMainAsync(old);
        await c.KeepWaitingAsync(old);
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);
        Assert.Single(_popups); // stale KeepWaiting did not mute the new outage
        await c.UseMainAsync(Request(c, RuleTarget.Home));
        Assert.Contains(c.Status.Targets, target => target.UsingMain);
    }

    [Fact]
    public async Task Stable_probes_and_a_pending_unanswered_grant_preserve_the_action_generation()
    {
        var c = Create();
        var down = Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Wifi, lanMs: null).WithLatency(ConnectionId.Wifi, null);
        await c.ApplyAsync(down, On());
        var pending = Request(c, RuleTarget.Home);
        Assert.True(pending.CanUseMain);
        await c.ApplyAsync(down, On());
        Assert.Equal(pending.Generation, Request(c, RuleTarget.Home).Generation);
        await c.UseMainAsync(pending);
        Assert.Equal(pending.Generation, Request(c, RuleTarget.Home).Generation);
        Assert.Equal(2, _host.Starts.Count);
        Assert.DoesNotContain(c.Status.Targets, target => target.UsingMain);
        Assert.Equal("unavailable", Selector(_host.Starts.Last(), "only-home").GetProperty("default").GetString());
    }

    [Fact]
    public async Task A_failed_start_cannot_queue_mobile_consent_from_a_nonrunning_snapshot()
    {
        var c = Create();
        _host.StartThrows = new IOException("startup failed");
        await c.ApplyAsync(Net(lanMs: null), On());
        Assert.Equal(SmartState.Starting, c.Status.State);
        await c.UseMainAsync(Request(c, RuleTarget.Home));
        _host.StartThrows = null;
        await c.ApplyAsync(Net(lanMs: null), On());
        var home = Selector(_host.Starts.Last(), "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
        Assert.Equal("unavailable", home.GetProperty("default").GetString());
    }

    static NetworkStatus Net(RoutingMode mode = RoutingMode.Phone, int phoneIndex = 31, bool lan = true, int? lanMs = 12,
                             bool healing = false, bool canModify = true, bool phone = true, string lanName = "Ethernet", string? lanDns = "192.168.86.1",
                             bool wifi = false, ConnectionId? carrier = null) =>
        new(mode,
            DetectionResult.Of(phone ? TestAdapters.Phone(phoneIndex) : null, phone ? DetectionIssue.None : DetectionIssue.NotFound,
                lan ? TestAdapters.Lan() with { Name = lanName, DnsServer = lanDns } : null, lan ? DetectionIssue.None : DetectionIssue.NotFound,
                wifi ? TestAdapters.Wifi() : null, wifi ? DetectionIssue.None : DetectionIssue.NotUsed),
            InternetPath.Phone, InternetPath.None,
            new Dictionary<ConnectionId, int?> { [ConnectionId.Phone] = 30, [ConnectionId.Lan] = lan ? lanMs : null },
            canModify, null, IsHealing: healing)
        { Carrier = carrier, HealTarget = healing ? (mode == RoutingMode.Phone ? ConnectionId.Lan : ConnectionId.Phone) : null };

    [Fact]
    public async Task Disabled_does_not_start()
    {
        var c = Create();

        await c.ApplyAsync(Net(), On(false));

        Assert.Empty(_host.Starts);
        Assert.Equal(SmartState.Off, c.Status.State);
    }

    [Fact]
    public async Task Starts_in_phone_mode_with_a_config_bound_to_both_adapters()
    {
        var c = Create();

        await c.ApplyAsync(Net(), On());

        var json = Assert.Single(_host.Starts);
        Assert.Contains("\"Ethernet 31\"", json);
        Assert.Contains("\"Ethernet\"", json);
        Assert.Contains("127.0.0.1:40000", json);
        Assert.Equal((SmartState.Running, 1, ConnectionId.Phone), (c.Status.State, c.Status.RuleCount, c.Status.DefaultExit));
    }

    [Theory]
    [InlineData(RoutingMode.Auto, true, "Paused in Auto mode")]
    [InlineData(RoutingMode.Phone, false, "Needs administrator rights")]
    public async Task Is_unavailable_and_stopped_when_not_applicable(RoutingMode mode, bool canModify, string message)
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(mode, canModify: canModify), On());

        Assert.Equal(1, _host.Stops);
        Assert.Equal((SmartState.Unavailable, message), (c.Status.State, c.Status.Message));
    }

    [Fact]
    public async Task Phone_lost_keeps_smart_running_on_the_remaining_lan()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(phone: false), On());
        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
    }

    // ---- Final pass C1: start with the LAN absent ----

    static AppSettings OnWithSavedLan(string? lanName) =>
        new() { SmartRouting = new SmartRoutingSettings { Enabled = true, LastLanInterface = lanName } };

    [Fact]
    public async Task Remembered_binding_does_not_reseed_old_lan_after_choosing_a_missing_replacement()
    {
        var c = Create();
        var settings = OnWithSavedLan("LAN A");
        await c.ApplyAsync(Net(lanName: "LAN A"), settings);
        var replacement = settings with { LanOverrideMac = "AA-BB-CC-00-00-12" };
        for (var i = 0; i < 2; i++)
        {
            // A is still physically present but no longer chosen; B has not been observed yet.
            var missing = Net() with { Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan() with { Name = "LAN A" }], replacement.Overrides) };
            await c.ApplyAsync(missing, replacement);
            Assert.Equal(SmartRoutingController.LanPlaceholder, Selector(_host.Starts.Last(), "lan").GetProperty("bind_interface").GetString());
            Assert.DoesNotContain("\"bind_interface\": \"LAN A\"", _host.Starts.Last());
        }
        Assert.Equal(2, _host.Starts.Count); // old-A key changed, stable missing-B state did not restart repeatedly
        var liveB = Net() with { Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Lan(12, replacement.LanOverrideMac!) with { Name = "LAN B" }], replacement.Overrides) };
        await c.ApplyAsync(liveB, replacement);
        Assert.Equal("LAN B", Selector(_host.Starts.Last(), "lan").GetProperty("bind_interface").GetString());
        await c.ApplyAsync(Net(lan: false), replacement);
        Assert.Equal("LAN B", Selector(_host.Starts.Last(), "lan").GetProperty("bind_interface").GetString());
    }

    [Fact]
    public async Task Remembered_binding_with_unverified_explicit_choice_stays_missing_on_startup()
    {
        var c = Create();
        var settings = OnWithSavedLan("unverified saved name") with { LanOverrideMac = "AA-BB-CC-00-00-12" };
        await c.ApplyAsync(Net(lan: false), settings);
        await c.ApplyAsync(Net(lan: false), settings);
        Assert.Equal(SmartRoutingController.LanPlaceholder, Selector(_host.Starts.Last(), "lan").GetProperty("bind_interface").GetString());
    }

    [Fact]
    public async Task Remembered_binding_cannot_reuse_another_slots_physically_present_off_adapter()
    {
        var c = Create();
        var settings = OnWithSavedLan(TestAdapters.Phone().Name) with
        {
            Mode = RoutingMode.Wifi, WifiOverrideMac = "AA-BB-CC-00-00-18", TurnedOff = [ConnectionId.Phone],
        };
        var net = Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Wifi) with
        {
            Adapters = AdapterDetector.Detect([TestAdapters.Phone(), TestAdapters.Wifi()], settings.Overrides, settings.TurnedOff),
        };
        await c.ApplyAsync(net.WithLatency(ConnectionId.Wifi, 20), settings);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(SmartRoutingController.LanPlaceholder, Selector(_host.Starts.Last(), "lan").GetProperty("bind_interface").GetString());
        Assert.DoesNotContain("\"bind_interface\": \"Ethernet 31\"", _host.Starts.Last());
    }

    [Fact]
    public async Task Starts_with_the_lan_absent_using_the_saved_lan_name()
    {
        var c = Create();

        await c.ApplyAsync(Net(lan: false), OnWithSavedLan("Ethernet 9"));

        var json = Assert.Single(_host.Starts);
        Assert.Contains("\"bind_interface\": \"Ethernet 9\"", json);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.False(!c.Status.Targets.Any(target => target.Target == RuleTarget.Home && (target.CanUseMain || target.UsingMain)));
    }

    [Fact]
    public async Task Starts_with_a_placeholder_when_no_lan_name_is_known_and_lan_only_traffic_waits()
    {
        var c = Create();

        await c.ApplyAsync(Net(lan: false), On());

        var json = Assert.Single(_host.Starts);
        Assert.Contains("\"bind_interface\": \"" + SmartRoutingController.LanPlaceholder + "\"", json);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.False(!c.Status.Targets.Any(target => target.Target == RuleTarget.Home && (target.CanUseMain || target.UsingMain)));

        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);
        Assert.Equal(new[] { "YouTube" }, Assert.Single(_popups));
    }

    [Fact]
    public async Task The_real_lan_appearing_with_another_name_restarts_once()
    {
        var c = Create();
        await c.ApplyAsync(Net(lan: false), On());

        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(1, _host.Stops);
        Assert.Contains("\"bind_interface\": \"Ethernet\"", _host.Starts[1]);
    }

    [Fact]
    public async Task The_saved_lan_name_matching_the_real_lan_does_not_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(lan: false), OnWithSavedLan("Ethernet"));

        await c.ApplyAsync(Net(lanDns: null), OnWithSavedLan("Ethernet")); // no DNS learnt either: same key

        Assert.Single(_host.Starts);
    }


    [Fact]
    public async Task Lan_lost_while_running_keeps_sing_box_running_and_marks_lan_offline()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(lan: false), On());

        Assert.Single(_host.Starts);
        Assert.Equal(0, _host.Stops);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.False(!c.Status.Targets.Any(target => target.Target == RuleTarget.Home && (target.CanUseMain || target.UsingMain)));
    }

    [Fact]
    public async Task Lan_returning_with_same_name_does_not_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lan: false), On());

        await c.ApplyAsync(Net(), On());

        Assert.Single(_host.Starts);
        Assert.Equal(0, _host.Stops);
    }

    [Fact]
    public async Task Lan_returning_renamed_restarts_once()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lan: false), On());

        await c.ApplyAsync(Net(lanName: "Ethernet 2"), On());
        await c.ApplyAsync(Net(lanName: "Ethernet 2"), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Contains("\"bind_interface\": \"Ethernet 2\"", _host.Starts[1]);
    }

    [Fact]
    public async Task Crash_while_lan_is_down_restarts_with_last_known_lan()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lan: false), On());

        _host.Crash();
        await c.HandleExitAsync(1);

        Assert.Equal(2, _host.Starts.Count);
        Assert.Contains("\"bind_interface\": \"Ethernet\"", _host.Starts[1]);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task Same_inputs_do_not_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(), On());

        Assert.Single(_host.Starts);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
    }

    [Fact]
    public async Task Heal_switches_the_default_selector_without_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(healing: true), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
    }

    [Fact]
    public async Task Adapter_rename_restarts_with_new_config()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(phoneIndex: 36), On()); // replugged phone: "Ethernet 36"

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(1, _host.Stops);
        Assert.Contains("\"Ethernet 36\"", _host.Starts[1]);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task Rule_change_restarts()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(), On() with { SmartRouting = On().SmartRouting.WithItem("youtube", false) });

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(0, c.Status.RuleCount);
    }

    [Fact]
    public async Task Unexpected_exit_restarts_then_faults_after_three_in_five_minutes()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        for (var i = 0; i < 3; i++)
        {
            _host.Crash();
            await c.HandleExitAsync(1);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(3, _host.Starts.Count); // initial + 2 restarts; the 3rd crash faults instead
        Assert.Equal(SmartState.Faulted, c.Status.State);
        Assert.Equal("Smart routing stopped — sing-box keeps crashing (see log)", c.Status.Message);
        Assert.Contains("Smart routing stopped — sing-box keeps crashing (see log)", _notes);

        await c.ApplyAsync(Net(), On(false));
        await c.ApplyAsync(Net(), On()); // user switches it off and on again
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    static string TunnelAddressOf(string json) => (string)System.Text.Json.Nodes.JsonNode.Parse(json)!["inbounds"]![0]!["address"]![0]!;

    [Fact]
    public async Task The_tunnel_avoids_a_range_another_adapter_holds()
    {
        var c = Create(usedSubnets: () => [System.Net.IPNetwork.Parse("172.19.0.0/20")]);

        await c.ApplyAsync(Net(), On());

        var address = TunnelAddressOf(_host.Starts.Single());
        Assert.NotEqual(TunnelAddress.Default, address);
        Assert.Contains(_logs, line => line.Contains(address)); // the log says which address it uses instead
    }

    [Fact]
    public async Task A_restart_after_a_crash_looks_at_the_used_ranges_again()
    {
        IReadOnlyList<System.Net.IPNetwork> used = [];
        var c = Create(usedSubnets: () => used);
        await c.ApplyAsync(Net(), On());
        Assert.Equal(TunnelAddress.Default, TunnelAddressOf(_host.Starts.Last()));

        used = [System.Net.IPNetwork.Parse("172.19.0.0/20")]; // Hyper-V took the range after sing-box was started
        _host.Crash();
        await c.HandleExitAsync(1);

        Assert.Equal(2, _host.Starts.Count);
        Assert.NotEqual(TunnelAddress.Default, TunnelAddressOf(_host.Starts.Last()));
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task A_change_in_the_used_ranges_does_not_restart_a_running_tunnel()
    {
        IReadOnlyList<System.Net.IPNetwork> used = [];
        var c = Create(usedSubnets: () => used);
        await c.ApplyAsync(Net(), On());

        used = [System.Net.IPNetwork.Parse("172.19.0.0/20")];
        await c.ApplyAsync(Net(), On());

        Assert.Single(_host.Starts);
    }

    [Fact]
    public async Task When_the_used_ranges_cannot_be_read_it_starts_with_the_default_address()
    {
        var c = Create(usedSubnets: () => throw new InvalidOperationException("no table"));

        await c.ApplyAsync(Net(), On());

        Assert.Equal(TunnelAddress.Default, TunnelAddressOf(_host.Starts.Single()));
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Contains(_logs, line => line.Contains("no table"));
    }

    [Fact]
    public async Task Crashes_spread_beyond_the_window_do_not_fault()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        for (var i = 0; i < 3; i++)
        {
            _host.Crash();
            await c.HandleExitAsync(1);
            _time.Advance(TimeSpan.FromMinutes(3));
        }

        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task Start_failure_counts_as_crash_and_faults_after_three()
    {
        var c = Create();
        _host.StartThrows = new FileNotFoundException("sing-box.exe not found");

        await c.ApplyAsync(Net(), On());
        Assert.NotEqual(SmartState.Running, c.Status.State);
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(), On());

        Assert.Equal(SmartState.Faulted, c.Status.State);
    }

    [Fact]
    public async Task Waiting_popup_is_raised_once_per_lan_outage()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On()); // LAN offline
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);

        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);
        await c.ProcessLineAsync(MatchYouTube.Replace("[42", "[43"));
        await c.ProcessLineAsync(FailLanOnly.Replace("[42", "[43"));

        Assert.Equal(new[] { "YouTube" }, Assert.Single(_popups));
        Assert.Equal(new[] { "YouTube" }, c.Status.Targets.SelectMany(target => target.Names).ToList());
    }

    [Fact]
    public async Task Failures_while_lan_is_online_do_not_count_as_waiting()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Empty(_popups);
        Assert.Empty(c.Status.Targets.SelectMany(target => target.Names).ToList());
    }

    [Fact]
    public async Task A_slow_but_answering_lan_is_not_offline()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: 1500), On()); // congested LAN: slow handshakes, traffic still flows
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ApplyAsync(Net(lanMs: 1500), On());

        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);

        Assert.True(!c.Status.Targets.Any(target => target.Target == RuleTarget.Home && (target.CanUseMain || target.UsingMain)));
        Assert.Empty(_popups);
        Assert.Empty(c.Status.Targets.SelectMany(target => target.Names).ToList());
    }

    [Fact]
    public async Task Keep_waiting_suppresses_until_the_lan_returns()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.KeepWaitingAsync(Request(c, RuleTarget.Home));
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);
        Assert.Empty(_popups);

        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(), On()); // LAN healthy x3 -> outage over
        await c.ApplyAsync(Net(lanMs: null), On());                    // new outage
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ProcessLineAsync(MatchYouTube.Replace("[42", "[44"));
        await c.ProcessLineAsync(FailLanOnly.Replace("[42", "[44"));

        Assert.Single(_popups);
    }

    [Fact]
    public async Task Use_phone_until_lan_back_switches_selector_and_reverts_after_three_healthy_checks()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());

        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));

        Assert.Contains("\"only-home\"", _host.Starts.Last());
        Assert.Equal(2, _host.Starts.Count);
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
        Assert.Empty(c.Status.Targets.SelectMany(target => target.Names).ToList());

        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(), On());
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
        await c.ApplyAsync(Net(), On());

        Assert.DoesNotContain(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
        Assert.Equal(3, _host.Starts.Count);
        Assert.Contains("Home back — exception traffic restored", _notes);
    }

    [Fact]
    public async Task Stats_poll_counts_lan_only_bytes_while_phone_is_default()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "youtube.com", "chrome.exe", ["lan", "only-home"], 10, 990));

        await c.PollStatsAsync();

        Assert.Equal(1000, c.Status.Today.Total);
    }

    [Fact]
    public async Task Stop_is_not_counted_as_a_crash()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.StopAsync();
        await c.ApplyAsync(Net(), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task Host_events_are_wired_to_the_controller()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);

        _host.RaiseLine(MatchYouTube);
        _host.RaiseLine(FailLanOnly);

        Assert.True(SpinWait.SpinUntil(() => _popups.Count == 1, TimeSpan.FromSeconds(5)));
    }

    // ---- R2: use-phone / keep-waiting only inside a real outage ----

    [Fact]
    public async Task Use_phone_while_lan_is_online_is_ignored()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));

        Assert.Empty(_api.Selects);
        Assert.DoesNotContain(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
    }

    [Fact]
    public async Task Keep_waiting_while_lan_is_online_is_ignored()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.KeepWaitingAsync(Request(c, RuleTarget.Home));

        await c.ApplyAsync(Net(lanMs: null), On()); // a real outage starts afterwards
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Single(_popups);
    }

    [Fact]
    public async Task Switching_off_and_on_clears_use_phone()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));
        Assert.Contains(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);

        await c.ApplyAsync(Net(), On(false));
        await c.ApplyAsync(Net(), On());

        Assert.DoesNotContain(c.Status.Targets, target => target.Target == RuleTarget.Home && target.UsingMain);
    }

    // ---- R3: popup noise on a flaky LAN ----

    [Fact]
    public async Task Lan_blip_shorter_than_delay_with_old_failures_raises_no_popup()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly); // dial failure while the LAN is still online

        await c.ApplyAsync(Net(lanMs: null), On()); // one null probe
        _time.Advance(TimeSpan.FromSeconds(5));
        await c.ApplyAsync(Net(), On()); // healthy again, well inside the delay

        Assert.Empty(_popups);
        Assert.Empty(c.Status.Targets.SelectMany(target => target.Names).ToList());
    }

    [Fact]
    public async Task Popup_waits_for_ten_seconds_of_lan_outage()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Empty(_popups);
        Assert.Equal(new[] { "YouTube" }, c.Status.Targets.SelectMany(target => target.Names).ToList()); // the card row shows it straight away

        _time.Advance(TimeSpan.FromSeconds(9));
        await c.ApplyAsync(Net(lanMs: null), On());
        Assert.Empty(_popups);

        _time.Advance(TimeSpan.FromSeconds(1));
        await c.ApplyAsync(Net(lanMs: null), On());
        Assert.Single(_popups);
    }

    // ---- R4: shutdown ----

    [Fact]
    public async Task Shutdown_stops_and_apply_afterwards_does_not_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ShutdownAsync();
        await c.ApplyAsync(Net(), On());
        _host.Crash();
        await c.HandleExitAsync(1);

        Assert.Equal(1, _host.Stops);
        Assert.Single(_host.Starts);
        Assert.False(_host.IsRunning);
    }

    // ---- R5: errors must not vanish ----

    [Fact]
    public async Task Throwing_free_port_counts_as_start_failure()
    {
        var c = Create(() => throw new InvalidOperationException("no ports"));

        await c.ApplyAsync(Net(), On());
        Assert.NotEqual(SmartState.Running, c.Status.State);
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(), On());

        Assert.Empty(_host.Starts);
        Assert.Equal(SmartState.Faulted, c.Status.State);
    }

    [Fact]
    public async Task Throwing_stop_does_not_escape_and_does_not_wedge()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _host.StopThrows = new IOException("access denied");

        await c.ApplyAsync(Net(RoutingMode.Auto), On()); // must not throw
        Assert.Equal(SmartState.Unavailable, c.Status.State);

        _host.StopThrows = null;
        await c.ApplyAsync(Net(phoneIndex: 36), On()); // the old process is still there: a changed key restarts it

        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(2, _host.Starts.Count);
    }

    [Fact]
    public async Task Throwing_event_subscriber_does_not_escape_ProcessLine()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        c.StatusChanged += _ => throw new InvalidOperationException("ui gone");
        c.WaitingDetected += _ => throw new InvalidOperationException("ui gone");

        var ex = await Record.ExceptionAsync(async () =>
        {
            await c.ProcessLineAsync(MatchYouTube);
            await c.ProcessLineAsync(FailLanOnly);
        });

        Assert.Null(ex);
    }

    // ---- R7: API health, disposal, toast ----

    [Fact]
    public async Task Failed_polls_after_grace_restart_sing_box_when_the_limit_is_reached()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _time.Advance(SmartRoutingController.ApiStartGrace);
        _api.ConnectionsUnreachable = true;

        for (var i = 0; i < SmartRoutingController.ApiFailureLimit - 1; i++) await c.PollStatsAsync();
        Assert.Single(_host.Starts);
        await c.PollStatsAsync();

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(1, _host.Stops);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task A_successful_poll_resets_the_failure_count()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _time.Advance(SmartRoutingController.ApiStartGrace);

        _api.ConnectionsUnreachable = true;
        for (var i = 0; i < SmartRoutingController.ApiFailureLimit - 1; i++) await c.PollStatsAsync();
        _api.ConnectionsUnreachable = false;
        await c.PollStatsAsync();
        _api.ConnectionsUnreachable = true;
        for (var i = 0; i < SmartRoutingController.ApiFailureLimit - 1; i++) await c.PollStatsAsync();

        Assert.Single(_host.Starts);
    }

    [Fact]
    public async Task Failed_polls_count_towards_the_crash_limit()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.ConnectionsUnreachable = true;

        for (var round = 0; round < SmartRoutingController.CrashLimit; round++)
        {
            // Each restart starts a new grace period. Advance once per round, not per poll: the polls of a round are one
            // second apart in real life, and ApiFailureLimit * ApiStartGrace would age the crashes out of CrashWindow.
            _time.Advance(SmartRoutingController.ApiStartGrace);
            for (var i = 0; i < SmartRoutingController.ApiFailureLimit; i++) await c.PollStatsAsync();
        }

        Assert.Equal(3, _host.Starts.Count);
        Assert.Equal(SmartState.Faulted, c.Status.State);
        Assert.False(_host.IsRunning);
    }

    [Fact]
    public async Task Api_client_is_disposed_on_restart_and_on_stop()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(phoneIndex: 36), On());
        Assert.Equal(1, _api.Disposals);

        await c.StopAsync();
        Assert.Equal(2, _api.Disposals);
    }

    [Fact]
    public async Task Recovery_toast_follows_applied_config_with_phone_membership_removed()
    {
        var c = Create();
        var restoredAtToast = false;
        c.Notify += _ =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
            var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
            restoredAtToast = home.GetProperty("default").GetString() == "lan"
                && !home.GetProperty("outbounds").EnumerateArray().Any(node => node.GetString() == "phone");
        };
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));
        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(), On());
        Assert.True(restoredAtToast);
    }

    [Fact]
    public async Task Lan_back_toast_is_not_raised_when_smart_routing_is_not_running()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));

        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(canModify: false), On());

        Assert.Empty(_notes);
    }

    // ---- Round 2 ----

    // N1: startup grace for the API-failure counter

    [Fact]
    public async Task Api_failures_during_startup_grace_do_not_count()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.ConnectionsUnreachable = true;

        for (var i = 0; i < 5; i++)
        {
            await c.PollStatsAsync();
            _time.Advance(TimeSpan.FromSeconds(5)); // 25 s in total: still inside the 30 s grace
        }

        Assert.Single(_host.Starts);
        Assert.Equal(0, _host.Stops);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(1, _logs.Count(l => l.Contains("Clash API not up yet")));
        Assert.DoesNotContain(_logs, l => l.Contains("exited") || l.Contains("unresponsive"));
    }

    [Fact]
    public async Task A_restart_gets_a_new_grace_period()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.ConnectionsUnreachable = true;
        _time.Advance(SmartRoutingController.ApiStartGrace);
        for (var i = 0; i < SmartRoutingController.ApiFailureLimit; i++) await c.PollStatsAsync(); // restarts
        Assert.Equal(2, _host.Starts.Count);

        for (var i = 0; i < SmartRoutingController.ApiFailureLimit + 2; i++) await c.PollStatsAsync(); // inside the new grace

        Assert.Equal(2, _host.Starts.Count);
    }

    // N2: a failed stop must not leave two sing-boxes

    [Fact]
    public async Task Failed_stop_does_not_start_a_second_instance()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _host.StopThrows = new IOException("access denied"); // StopAsync throws and the process stays up

        await c.ApplyAsync(Net(phoneIndex: 36), On()); // changed key: wants a restart

        Assert.Single(_host.Starts);
        Assert.Contains(_logs, l => l.Contains("could not stop the previous sing-box"));

        await c.ApplyAsync(Net(phoneIndex: 36), On());
        await c.ApplyAsync(Net(phoneIndex: 36), On()); // third crash faults it
        Assert.Single(_host.Starts);
        Assert.Equal(SmartState.Faulted, c.Status.State);
    }

    [Fact]
    public async Task Failed_stop_status_message_is_honest()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _host.StopThrows = new IOException("access denied");

        await c.ApplyAsync(Net(RoutingMode.Auto), On());

        Assert.Equal(SmartState.Unavailable, c.Status.State);
        Assert.Equal("sing-box could not be stopped (see log)", c.Status.Message);
    }

    [Fact]
    public async Task Shutdown_with_a_throwing_stop_does_not_escape_and_stays_latched()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _host.StopThrows = new IOException("access denied");

        await c.ShutdownAsync();
        _host.StopThrows = null;
        await c.ApplyAsync(Net(phoneIndex: 36), On());

        Assert.Single(_host.Starts);
        Assert.Contains(_logs, l => l.Contains("stopping sing-box failed"));
    }

    // N3: the toast only follows a selector move that really happened

    [Fact]
    public async Task Recovery_toast_waits_for_successful_membership_restart_and_retries()
    {
        var c = Create();
        await c.ApplyAsync(Net(lanMs: null), On());
        await c.UseMainAsync(Request(c, RuleTarget.Home, ConnectionId.Phone));
        _host.StartThrows = new InvalidOperationException("failed recovery restart");
        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(), On());
        Assert.Empty(_notes);
        Assert.Equal(SmartState.Starting, c.Status.State);
        _host.StartThrows = null;
        await c.ApplyAsync(Net(), On());
        Assert.Single(_notes);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    // N4: a LAN without DNS yet must not forget a known one

    [Fact]
    public async Task Lan_present_without_dns_does_not_restart()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(lanDns: null), On());

        Assert.Single(_host.Starts);
        Assert.Equal(0, _host.Stops);
    }

    // N5: nothing is processed after shutdown

    [Fact]
    public async Task Lines_after_shutdown_are_ignored()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);
        await c.ShutdownAsync();
        var statusEvents = 0;
        c.StatusChanged += _ => statusEvents++;

        await c.ProcessLineAsync(MatchYouTube);
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Equal(0, statusEvents);
        Assert.Empty(_popups);
    }

    // ---- Final pass I1: LAN mode keeps Smart routing running ----

    [Fact]
    public async Task Lan_mode_keeps_running_with_the_default_on_the_lan()
    {
        var c = Create();

        await c.ApplyAsync(Net(RoutingMode.Lan), On());

        Assert.Single(_host.Starts);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
    }

    [Fact]
    public async Task Lan_mode_healing_flips_the_default_selector_to_the_phone()
    {
        var c = Create();
        await c.ApplyAsync(Net(RoutingMode.Lan), On());

        await c.ApplyAsync(Net(RoutingMode.Lan, healing: true), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
    }

    [Fact]
    public async Task Lan_mode_with_the_lan_absent_defaults_to_the_phone_while_sing_box_keeps_running()
    {
        var c = Create();
        await c.ApplyAsync(Net(RoutingMode.Lan), On());

        await c.ApplyAsync(Net(RoutingMode.Lan, lan: false), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Equal(1, _host.Stops);
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
        Assert.Equal("unavailable", Selector(_host.Starts.Last(), "only-home").GetProperty("default").GetString());
    }

    // ---- Live-fix 1 (L3) ----

    static NetworkStatus LanModeWithLan(AdapterInfo lan) =>
        new(RoutingMode.Lan, DetectionResult.Of(TestAdapters.Phone(), DetectionIssue.None, lan, DetectionIssue.None),
            InternetPath.Lan, InternetPath.None,
            new Dictionary<ConnectionId, int?> { [ConnectionId.Phone] = 30, [ConnectionId.Lan] = 12 },
            true, null);

    [Fact]
    public async Task Lan_mode_with_a_normal_lan_keeps_the_default_on_the_lan()
    {
        var c = Create();

        await c.ApplyAsync(LanModeWithLan(TestAdapters.Lan()), On());

        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
    }

    [Theory]
    [InlineData(false, "192.168.86.42")] // detected but no gateway
    [InlineData(true, null)]             // detected but no IPv4 yet
    public async Task Lan_mode_with_a_lan_that_is_detected_but_unusable_defaults_to_the_phone(bool hasGateway, string? ipv4)
    {
        var c = Create();

        await c.ApplyAsync(LanModeWithLan(TestAdapters.Lan() with { HasGateway = hasGateway, IPv4 = ipv4 }), On());

        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
    }

    [Fact]
    public async Task A_saved_lan_name_equal_to_the_phone_name_uses_the_placeholder()
    {
        var c = Create();

        await c.ApplyAsync(Net(lan: false), OnWithSavedLan("Ethernet 31")); // the phone adapter in Net() is "Ethernet 31"

        var json = Assert.Single(_host.Starts);
        Assert.Contains("\"bind_interface\": \"" + SmartRoutingController.LanPlaceholder + "\"", json);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"bind_interface\": \"Ethernet 31\""), m => true); // only the phone outbound is bound to it
    }

    [Fact]
    public async Task Lan_only_waiting_still_works_in_lan_mode()
    {
        // The carve-out is entry 0 of the LAN profile (rule index 3).
        var c = Create(catalog: V4Catalog);
        await c.ApplyAsync(Net(RoutingMode.Lan), On());
        await c.ApplyAsync(Net(RoutingMode.Lan, lanMs: null), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);

        await c.ProcessLineAsync("+0300 2026-10-02 16:50:47 DEBUG [42 1ms] router: match[3] domain_suffix=update.code.visualstudio.com => route(only-home)");
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Equal(new[] { "VS Code updates" }, Assert.Single(_popups));
        Assert.DoesNotContain(_api.Selects, select => select.Group != "default" && select.Outbound == "phone");
    }

    [Fact]
    public async Task A_lan_list_item_waits_for_the_lan_in_the_lan_profile()
    {
        // LAN profile entries: vscode-updates (3), claude (4), youtube (6; claude has a process and a domain rule): the LAN list is active after the phone entries.
        var c = Create(catalog: V4Catalog);
        await c.ApplyAsync(Net(RoutingMode.Lan), On());
        await c.ApplyAsync(Net(RoutingMode.Lan, lanMs: null), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay);

        await c.ProcessLineAsync("+0300 2026-10-02 16:50:47 DEBUG [42 1ms] router: match[6] domain_suffix=youtube.com => route(only-home)");
        await c.ProcessLineAsync(FailLanOnly);

        Assert.Equal(new[] { "YouTube" }, Assert.Single(_popups));
        Assert.DoesNotContain(_api.Selects, select => select.Group != "default" && select.Outbound == "phone");
    }

    // ---- Final pass I2: Auto pauses ----

    [Fact]
    public async Task Auto_mode_pauses_smart_routing_with_a_message()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        await c.ApplyAsync(Net(RoutingMode.Auto), On());

        Assert.Equal(1, _host.Stops);
        Assert.Equal((SmartState.Unavailable, "Paused in Auto mode"), (c.Status.State, c.Status.Message));
    }

    // ---- Task 11: Smart routing pauses while Wi-Fi carries the internet ----

    [Fact]
    public async Task Wifi_mode_runs_smart_routing()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Wifi).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Wifi, c.Status.DefaultExit);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
    }

    [Fact]
    public async Task Lan_unplugged_with_wifi_present_runs_on_wifi()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(RoutingMode.Lan, lan: false, wifi: true, carrier: ConnectionId.Wifi).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Wifi, c.Status.DefaultExit);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
    }

    [Fact]
    public async Task Leaving_wifi_keeps_running_and_recompiles_changed_selector_membership()
    {
        var c = Create();
        await c.ApplyAsync(Net(RoutingMode.Lan), On());
        await c.ApplyAsync(Net(RoutingMode.Lan, lan: false, wifi: true, carrier: ConnectionId.Wifi).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        await c.ApplyAsync(Net(RoutingMode.Lan, wifi: true, carrier: ConnectionId.Lan).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
        Assert.Equal(3, _host.Starts.Count);
    }

    [Fact]
    public async Task Phone_carrier_keeps_running()
    {
        var c = Create();

        // Healed from LAN to the phone; Wi-Fi present but not involved.
        await c.ApplyAsync(Net(RoutingMode.Lan, healing: true, wifi: true, carrier: ConnectionId.Phone), On());

        Assert.Equal(SmartState.Running, c.Status.State);
    }

    // ---- Final-review fix C2: Mode=Wifi must pause even when Carrier has already moved off Wi-Fi ----

    [Fact]
    public async Task Wifi_profile_can_run_on_lan_carrier()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Lan).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
    }

    [Fact]
    public async Task Wifi_profile_can_run_on_phone_without_spilling_home_rules()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(RoutingMode.Wifi, wifi: true, carrier: ConnectionId.Phone).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
    }

    [Fact]
    public async Task Wifi_profile_with_missing_wifi_can_run_on_lan()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(RoutingMode.Wifi, wifi: false, carrier: ConnectionId.Lan).WithLatency(ConnectionId.Wifi, 20), On());
        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Lan, c.Status.DefaultExit);
        using var json = System.Text.Json.JsonDocument.Parse(_host.Starts.Last());
        var home = json.RootElement.GetProperty("outbounds").EnumerateArray().Single(node => node.GetProperty("tag").GetString() == "only-home");
        Assert.DoesNotContain(home.GetProperty("outbounds").EnumerateArray(), node => node.GetString() == "phone");
    }

    // ---- Final pass M1: why it failed ----

    [Fact]
    public async Task Faulted_status_carries_the_cleaned_last_error()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ProcessLineAsync("\u001b[31m+0300 2026-10-02 16:50:47 FATAL [42 1ms] start service: listen tcp 127.0.0.1:40000: bind: access denied\u001b[0m");

        for (var i = 0; i < 3; i++)
        {
            _host.Crash();
            await c.HandleExitAsync(1);
        }

        Assert.Equal(SmartState.Faulted, c.Status.State);
        Assert.Equal("Smart routing stopped — sing-box keeps crashing (see log)", c.Status.Message);
        Assert.Equal("FATAL start service: listen tcp 127.0.0.1:40000: bind: access denied", c.Status.Detail);
    }

    [Fact]
    public async Task Faulted_detail_for_a_start_failure_is_the_exception_message_and_is_truncated()
    {
        var c = Create();
        _host.StartThrows = new FileNotFoundException(new string('x', 300));

        for (var i = 0; i < 3; i++) await c.ApplyAsync(Net(), On());

        Assert.Equal(SmartState.Faulted, c.Status.State);
        Assert.NotNull(c.Status.Detail);
        Assert.True(c.Status.Detail!.Length <= 120, c.Status.Detail);
        Assert.EndsWith("…", c.Status.Detail);
    }

    [Fact]
    public async Task Detail_is_null_unless_faulted()
    {
        var c = Create();

        await c.ApplyAsync(Net(), On());

        Assert.Null(c.Status.Detail);
    }

    [Fact]
    public async Task Faulted_detail_prefers_the_fatal_line_over_later_lan_dial_errors()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        await c.ApplyAsync(Net(lanMs: null), On()); // an outage: the log fills with LAN-only dial timeouts
        await c.ProcessLineAsync("FATAL[0000] initialize router: parse rule[3]: bad regexp");
        await c.ProcessLineAsync(FailLanOnly);
        await c.ProcessLineAsync(FailLanOnly.Replace("[42", "[43"));

        for (var i = 0; i < 3; i++)
        {
            _host.Crash();
            await c.HandleExitAsync(1);
        }

        Assert.Equal(SmartState.Faulted, c.Status.State);
        Assert.Equal("FATAL initialize router: parse rule[3]: bad regexp", c.Status.Detail);
    }

    // ---- usage (v3) ----

    [Fact]
    public async Task A_poll_records_phone_and_lan_bytes_per_row()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "youtube.com", "chrome.exe", ["lan", "only-home"], 0, 1000));
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 200));

        await c.PollStatsAsync();

        var rows = (await c.GetUsageAsync()).Days.Values.Single().Rows;
        Assert.Equal(1000, rows["youtube"].Lan.Total);
        Assert.Equal(200, rows["app:chrome.exe"].Phone.Total);
    }

    [Fact]
    public async Task TodayTotals_shows_the_phone_and_lan_bytes_after_a_poll()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "youtube.com", "chrome.exe", ["lan", "only-home"], 0, 1000));
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 200));

        await c.PollStatsAsync();

        Assert.Equal(new ExitTotals(200, 1000), c.TodayTotals);
    }

    [Fact]
    public void TodayTotals_shows_restored_usage_immediately()
    {
        var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        var restored = new UsageSnapshot(new Dictionary<DateOnly, UsageDay>
        {
            [today] = new(new Dictionary<string, UsageRow> { ["youtube"] = new(new Traffic(0, 300), new Traffic(5, 6), 0) }, 0),
        }, new Dictionary<string, UsageRate>());

        var c = Create(restored: restored);

        Assert.Equal(new ExitTotals(300, 11), c.TodayTotals);
    }

    [Fact]
    public async Task ClearUsageAsync_zeroes_TodayTotals()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 200));
        await c.PollStatsAsync();

        await c.ClearUsageAsync();

        Assert.Equal(new ExitTotals(0, 0), c.TodayTotals);
    }

    [Fact]
    public async Task TodayTotals_survives_an_unreachable_api_poll()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 200));
        await c.PollStatsAsync();

        _api.ConnectionsUnreachable = true;
        await c.PollStatsAsync();

        Assert.Equal(new ExitTotals(200, 0), c.TodayTotals);
    }

    [Fact]
    public async Task Bytes_of_closed_connections_are_unattributed_and_split_with_the_phone_adapter_counter()
    {
        var counters = new FakeAdapterCounters();
        counters.ByIndex[31] = new Traffic(1000, 4000); // the phone: sent and received both count
        var c = Create(counters: counters);
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 100));
        await c.PollStatsAsync();

        _api.ClosedDownload = 500; // connections that opened and closed between the two polls
        counters.ByIndex[31] = new Traffic(1100, 4500);
        await c.PollStatsAsync();

        var day = (await c.GetUsageAsync()).Days.Values.Single();
        Assert.Equal(600, day.Rows[UsageAttribution.UnattributedKey].Phone.Total);
        Assert.Equal(600, day.PhoneAdapterBytes);
        Assert.Equal([31, 31], counters.Reads); // one read per poll, by the phone's interface index: no adapter listing
    }

    [Fact]
    public async Task A_failing_adapter_counter_does_not_stop_recording_and_is_logged_once()
    {
        var counters = new FakeAdapterCounters { Throws = new InvalidOperationException("no stats") };
        var c = Create(counters: counters);
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 100));

        await c.PollStatsAsync();
        _api.Connections[0] = _api.Connections[0] with { Download = 150 };
        await c.PollStatsAsync();

        Assert.Equal(150, (await c.GetUsageAsync()).Days.Values.Single().Rows["app:chrome.exe"].Phone.Total);
        Assert.Equal(1, _logs.Count(l => l.Contains("byte counter failed")));
    }

    [Fact]
    public async Task A_restart_resets_the_baselines_so_the_new_process_totals_count_in_full()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 100));
        await c.PollStatsAsync();

        await c.ApplyAsync(Net(phoneIndex: 36), On()); // the phone was replugged: sing-box restarts, its totals start from zero
        _api.Connections.Clear();
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 300));
        _api.ClosedDownload = 2000;
        await c.PollStatsAsync();

        var day = (await c.GetUsageAsync()).Days.Values.Single();
        Assert.Equal(400, day.Rows["app:chrome.exe"].Phone.Total);
        Assert.Equal(2000, day.Rows[UsageAttribution.UnattributedKey].Phone.Total);
        Assert.Equal(1, day.Gaps); // the restart is marked, so the kept-off-4G figure says "at least"
    }

    [Fact]
    public async Task An_unreachable_api_clears_the_live_rates_but_keeps_the_history()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 9_000_000));
        await c.PollStatsAsync();
        Assert.NotEmpty((await c.GetUsageAsync()).Rates);

        _api.ConnectionsUnreachable = true;
        await c.PollStatsAsync();

        var usage = await c.GetUsageAsync();
        Assert.Empty(usage.Rates);
        Assert.Equal(9_000_000, usage.Days.Values.Single().Rows["app:chrome.exe"].Phone.Total);
    }

    [Fact]
    public async Task LiveSpeed_is_zero_before_any_poll()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);
    }

    [Fact]
    public async Task LiveSpeed_totals_everything_through_each_exit_and_fades_once_traffic_stops()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "youtube.com", "chrome.exe", ["lan", "only-home"], 0, 3_000_000));
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "firefox.exe", ["phone", "default"], 0, 6_000_000));
        _api.ClosedDownload = 3_000_000; // short connections that closed between polls: no adapter reading, the phone is the default exit

        await c.PollStatsAsync();

        Assert.Equal(new UsageRate(3_000_000, 1_000_000), c.LiveSpeed);

        _time.Advance(RateWindowPlusOneSecond);
        await c.PollStatsAsync();

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);
    }

    static readonly TimeSpan RateWindowPlusOneSecond = UsageCounter.RateWindow + TimeSpan.FromSeconds(1);

    [Fact]
    public async Task LiveSpeed_is_zero_after_an_unreachable_api_poll()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 9_000_000));
        await c.PollStatsAsync();
        Assert.NotEqual(0, c.LiveSpeed.Total);

        _api.ConnectionsUnreachable = true;
        await c.PollStatsAsync();

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);
    }

    [Fact]
    public async Task LiveSpeed_is_zero_when_a_poll_finds_sing_box_no_longer_running()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 9_000_000));
        await c.PollStatsAsync();
        Assert.NotEqual(0, c.LiveSpeed.Total);

        _host.Crash(); // the exit event is still queued behind the gate: a stale figure must not linger meanwhile
        await c.PollStatsAsync();

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);
    }

    [Fact]
    public async Task LiveSpeed_is_zero_after_a_restart_and_after_stopping()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 9_000_000));
        await c.PollStatsAsync();
        Assert.NotEqual(0, c.LiveSpeed.Total);

        await c.ApplyAsync(Net(phoneIndex: 36), On()); // the phone was replugged: sing-box restarts

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);

        _api.Connections.Clear();
        _api.Connections.Add(new SingBoxConnection("2", "example.com", "chrome.exe", ["phone", "default"], 0, 9_000_000));
        await c.PollStatsAsync();
        Assert.NotEqual(0, c.LiveSpeed.Total);

        await c.StopAsync();

        Assert.Equal(new UsageRate(0, 0), c.LiveSpeed);
    }

    [Fact]
    public async Task TakeUsageIfChanged_returns_a_snapshot_once_per_change()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        Assert.Null(await c.TakeUsageIfChangedAsync());

        _api.Connections.Add(new SingBoxConnection("1", "example.com", "chrome.exe", ["phone", "default"], 0, 100));
        await c.PollStatsAsync();

        Assert.NotNull(await c.TakeUsageIfChangedAsync());
        Assert.Null(await c.TakeUsageIfChangedAsync());
    }

    [Fact]
    public async Task ClearUsage_wipes_the_history_and_todays_kept_figure()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On());
        _api.Connections.Add(new SingBoxConnection("1", "youtube.com", "chrome.exe", ["lan", "only-home"], 0, 1000));
        await c.PollStatsAsync();
        Assert.Equal(1000, c.Status.Today.Total);

        await c.ClearUsageAsync();

        Assert.Empty((await c.GetUsageAsync()).Days);
        Assert.Equal(0, c.Status.Today.Total);
    }

    [Fact]
    public async Task Restored_usage_continues_and_feeds_todays_kept_figure()
    {
        var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        var restored = new UsageSnapshot(
            new Dictionary<DateOnly, UsageDay>
            {
                [today] = new(new Dictionary<string, UsageRow> { ["youtube"] = new(default, new Traffic(0, 700), 700) }, 0),
            },
            new Dictionary<string, UsageRate>());

        var c = Create(restored: restored);

        Assert.Equal(700, c.Status.Today.Total);
        Assert.Equal(700, c.Status.Today.BytesByEntry["youtube"]);
    }

    // ---- profiles (v4) ----

    [Fact]
    public async Task Phone_mode_runs_the_lan_exceptions_and_the_carve_outs()
    {
        var c = Create(catalog: V4Catalog);

        await c.ApplyAsync(Net(RoutingMode.Phone), On());

        var json = Assert.Single(_host.Starts);
        Assert.Contains("youtube.com", json);
        Assert.Contains("update.code.visualstudio.com", json);
        Assert.DoesNotContain("claude.ai", json);
        Assert.Equal(ConnectionId.Phone, c.Status.Profile);
        Assert.Equal(2, c.Status.RuleCount);
    }

    [Fact]
    public async Task Switching_to_lan_mode_restarts_with_the_phone_rules()
    {
        var c = Create(catalog: V4Catalog);
        await c.ApplyAsync(Net(RoutingMode.Phone), On());

        await c.ApplyAsync(Net(RoutingMode.Lan), On());

        Assert.Equal(2, _host.Starts.Count);
        var json = _host.Starts[^1];
        Assert.Contains("claude.ai", json);
        Assert.Contains("update.code.visualstudio.com", json); // the carve-out is active in both profiles
        // The LAN list stays active (after the phone rule): those downloads wait for the LAN instead of riding 4G.
        Assert.True(json.IndexOf("claude.ai", StringComparison.Ordinal) < json.IndexOf("youtube.com", StringComparison.Ordinal));
        Assert.Equal(ConnectionId.Lan, c.Status.Profile);
        Assert.Equal(3, c.Status.RuleCount);
        Assert.Equal(SmartState.Running, c.Status.State);
    }

    [Fact]
    public async Task Switching_back_to_phone_mode_restores_the_lan_rules()
    {
        var c = Create(catalog: V4Catalog);
        await c.ApplyAsync(Net(RoutingMode.Lan), On());

        await c.ApplyAsync(Net(RoutingMode.Phone), On());

        Assert.Equal(2, _host.Starts.Count);
        Assert.Contains("youtube.com", _host.Starts[^1]);
        Assert.DoesNotContain("claude.ai", _host.Starts[^1]);
    }

    [Fact]
    public async Task Lan_profile_with_the_lan_unplugged_heals_to_the_phone_and_raises_no_popup_by_itself()
    {
        var c = Create(catalog: V4Catalog);

        await c.ApplyAsync(Net(RoutingMode.Lan, lan: false), On());
        _time.Advance(SmartRoutingController.LanOfflinePopupDelay + TimeSpan.FromSeconds(1));
        await c.ApplyAsync(Net(RoutingMode.Lan, lan: false), On());

        Assert.Equal(SmartState.Running, c.Status.State);
        Assert.Equal(ConnectionId.Phone, c.Status.DefaultExit); // unmatched traffic heals onto the phone, as LAN mode does today
        Assert.Contains("claude.ai", _host.Starts[^1]);       // the phone exceptions are still there
        Assert.Empty(_popups);
        Assert.Empty(c.Status.Targets.SelectMany(target => target.Names).ToList());
    }

    [Theory]
    [InlineData(RoutingMode.Phone, false, 1)] // Phone profile runs the LAN list: a phone-list edit is inactive
    [InlineData(RoutingMode.Phone, true, 2)]  // ... and a LAN-list edit restarts sing-box
    [InlineData(RoutingMode.Lan, false, 2)]   // LAN profile runs the phone list (and the LAN list): a phone-list edit restarts
    [InlineData(RoutingMode.Lan, true, 2)]    // ... and so does a LAN-list edit: the LAN list stays active in the LAN profile
    public async Task Only_a_rule_edit_in_a_list_the_active_profile_runs_restarts_sing_box(RoutingMode mode, bool editLanList, int starts)
    {
        var c = Create(catalog: V4Catalog);
        var settings = On();
        await c.ApplyAsync(Net(mode), settings);
        var rule = new UserRule(UserRuleType.App, "x.exe");

        var edited = new AppSettings
        {
            SmartRouting = editLanList ? settings.SmartRouting.WithUserRule(rule) : settings.SmartRouting.WithPhoneUserRule(rule),
        };
        await c.ApplyAsync(Net(mode), edited);

        Assert.Equal(starts, _host.Starts.Count);
    }

    static MeasuredTraffic Measured(string? process, RouteExit exit, long up, long down) => new(process, exit, new Traffic(up, down));

    [Fact]
    public async Task With_smart_off_the_measured_traffic_is_recorded_and_the_card_totals_move()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 10, 90));

        await c.PollStatsAsync();

        var day = (await c.GetUsageAsync()).Days.Values.Single();
        Assert.Equal(100, day.Rows["app:chrome.exe"].Phone.Total);
        Assert.Equal(new ExitTotals(100, 0), c.TodayTotals);
        Assert.True(c.IsMeasuring);
    }

    [Fact]
    public async Task While_no_trace_runs_applying_does_not_hand_it_the_adapters()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);

        await c.ApplyAsync(Net(), On()); // sing-box counts the usage: the widget applies every 5-10 s like this
        await c.PollStatsAsync();
        await c.ApplyAsync(Net(), On());

        Assert.Equal(0, traffic.AdapterSets);
    }

    [Fact]
    public async Task A_trace_that_cannot_start_is_not_handed_the_adapters_on_every_poll()
    {
        var traffic = new FakeTrafficSource { StartError = "Access is denied" };
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));

        await c.PollStatsAsync();
        await c.PollStatsAsync();

        Assert.Equal(0, traffic.AdapterSets);
    }

    [Fact]
    public async Task A_restarted_trace_gets_the_adapters_that_changed_while_it_was_stopped()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(phoneIndex: 31), On(false));
        await c.PollStatsAsync(); // the trace starts
        await c.ApplyAsync(Net(phoneIndex: 31), On());
        await c.PollStatsAsync(); // sing-box runs: the trace stops

        await c.ApplyAsync(Net(phoneIndex: 36), On()); // replugged while nothing was tracing
        await c.ApplyAsync(Net(phoneIndex: 36), On(false));
        await c.PollStatsAsync();

        Assert.Equal(36, traffic.Phone!.Index);
    }

    [Fact]
    public async Task The_trace_gets_the_adapters_when_it_starts_and_follows_a_replugged_phone_while_it_runs()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);

        await c.ApplyAsync(Net(phoneIndex: 31), On(false));
        await c.PollStatsAsync(); // the trace starts
        Assert.Equal(31, traffic.Phone!.Index);

        await c.ApplyAsync(Net(phoneIndex: 36), On(false));
        Assert.Equal(36, traffic.Phone!.Index);
        Assert.NotNull(traffic.Lan);
    }

    [Fact]
    public async Task While_sing_box_runs_the_measured_traffic_is_discarded_not_counted_twice()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On());
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 500));

        await c.PollStatsAsync();

        Assert.Empty((await c.GetUsageAsync()).Days);
        Assert.Empty(traffic.Pending); // drained and dropped, so it does not pile up for later
        Assert.False(c.IsMeasuring);
    }

    [Fact]
    public async Task Switching_smart_on_and_off_counts_only_the_traffic_measured_while_it_was_off()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On());
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 500));
        await c.PollStatsAsync(); // discarded: sing-box counted this one

        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 50));
        await c.PollStatsAsync();

        Assert.Equal(50, (await c.GetUsageAsync()).Days.Values.Single().Rows["app:chrome.exe"].Phone.Total);
        Assert.True(c.IsMeasuring);

        await c.ApplyAsync(Net(), On()); // Smart back on: measuring ends
        Assert.False(c.IsMeasuring);
    }

    [Fact]
    public async Task A_traffic_source_that_cannot_start_is_logged_once_and_never_blocks_anything()
    {
        var traffic = new FakeTrafficSource { StartError = "Access is denied" };
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));

        await c.PollStatsAsync();
        await c.PollStatsAsync();

        Assert.Equal(1, _logs.Count(l => l.Contains("Access is denied")));
        Assert.False(c.IsMeasuring);
        Assert.Empty((await c.GetUsageAsync()).Days);

        traffic.StartError = null; // e.g. the widget was restarted elevated: the next poll starts it
        await c.PollStatsAsync();
        Assert.True(c.IsMeasuring);
    }

    [Fact]
    public async Task A_trace_that_stops_by_itself_marks_a_gap_for_the_day()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 10));
        await c.PollStatsAsync();

        traffic.IsRunning = false; // someone stopped the session
        traffic.StartError = "session in use";
        await c.PollStatsAsync();

        Assert.Equal(1, (await c.GetUsageAsync()).Days.Values.Single().Gaps);
        Assert.False(c.IsMeasuring);
    }

    [Fact]
    public async Task Live_speed_works_while_measuring()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 6000));

        await c.PollStatsAsync();

        Assert.Equal(2000, c.LiveSpeed.PhoneBytesPerSecond);
    }

    [Fact]
    public async Task Applying_again_while_smart_is_off_keeps_the_adapter_baseline_and_the_live_speed()
    {
        var counters = new FakeAdapterCounters();
        counters.ByIndex[31] = new Traffic(0, 1000);
        var traffic = new FakeTrafficSource();
        var c = Create(counters: counters, traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        await c.PollStatsAsync(); // baseline 1000

        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 6000));
        await c.PollStatsAsync();
        await c.ApplyAsync(Net(), On(false)); // the widget refreshes every 5-10 s: this must not reset anything
        counters.ByIndex[31] = new Traffic(0, 1500);
        await c.PollStatsAsync();

        Assert.Equal(500, (await c.GetUsageAsync()).Days.Values.Single().PhoneAdapterBytes);
        Assert.Equal(2000, c.LiveSpeed.PhoneBytesPerSecond);
    }

    [Fact]
    public async Task Shutdown_disposes_the_traffic_source()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));

        await c.ShutdownAsync();

        Assert.True(traffic.Disposed);
        Assert.False(c.IsMeasuring);
    }

    [Fact]
    public async Task Sing_boxs_own_packets_seen_just_before_it_stops_are_not_booked_as_usage()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On()); // sing-box running
        traffic.Pending.Add(Measured("sing-box.exe", RouteExit.Phone, 0, 700)); // its own packets, not yet discarded by a poll

        await c.ApplyAsync(Net(), On(false)); // Smart off: sing-box stops
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 40));
        await c.PollStatsAsync();

        var rows = (await c.GetUsageAsync()).Days.Values.Single().Rows;
        Assert.DoesNotContain("app:sing-box.exe", rows.Keys);
        Assert.Equal(40, rows["app:chrome.exe"].Phone.Total);
    }

    [Fact]
    public async Task With_nobody_looking_at_the_usage_no_trace_runs_and_nothing_is_counted()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic, watched: false);
        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 500));

        await c.PollStatsAsync();

        Assert.Equal(0, traffic.StartAttempts);
        Assert.False(c.IsMeasuring);
        Assert.Empty((await c.GetUsageAsync()).Days);
    }

    [Fact]
    public async Task Opening_the_usage_view_starts_the_trace_on_the_next_poll()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic, watched: false);
        await c.ApplyAsync(Net(), On(false));
        await c.PollStatsAsync();

        c.SetUsageWatched(true);
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 500));
        await c.PollStatsAsync();

        Assert.True(traffic.IsRunning);
        Assert.True(c.IsMeasuring);
        Assert.Equal(500, (await c.GetUsageAsync()).Days.Values.Single().Rows["app:chrome.exe"].Phone.Total);
    }

    [Fact]
    public async Task Closing_the_usage_view_stops_the_trace_and_marks_a_gap_for_the_day()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        traffic.Pending.Add(Measured("chrome.exe", RouteExit.Phone, 0, 10));
        await c.PollStatsAsync();

        c.SetUsageWatched(false);
        await c.PollStatsAsync();

        Assert.False(traffic.IsRunning);
        Assert.False(c.IsMeasuring);
        Assert.Equal(1, (await c.GetUsageAsync()).Days.Values.Single().Gaps);
    }

    [Fact]
    public async Task While_sing_box_runs_the_trace_is_stopped_because_sing_box_counts_the_usage()
    {
        var traffic = new FakeTrafficSource();
        var c = Create(traffic: traffic);
        await c.ApplyAsync(Net(), On(false));
        await c.PollStatsAsync();
        Assert.True(traffic.IsRunning);

        await c.ApplyAsync(Net(), On());
        await c.PollStatsAsync();

        Assert.False(traffic.IsRunning);
    }

    [Fact]
    public async Task Without_a_traffic_source_nothing_changes()
    {
        var c = Create();
        await c.ApplyAsync(Net(), On(false));

        await c.PollStatsAsync();

        Assert.False(c.IsMeasuring);
        Assert.Empty((await c.GetUsageAsync()).Days);
    }
}
