using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PsApp.Core.Api;
using PsApp.Core.Auth;
using PsApp.Core.Push;
using PsApp.Core.ShareScreen;
using PsApp.Core.Video;
using PsApp.Core.Voice;

namespace PsApp.Windows;

public partial class MainWindow : Window
{
    // Video pipeline (decoded frame to bitmap)
    private readonly object _frameLock = new();
    private byte[]? _pending;
    private int _pendingW, _pendingH;
    private int _renderQueued;
    private WriteableBitmap? _bitmap;

    // Current viewing session
    private ShareScreenViewer? _viewer;
    private FfmpegH264Decoder? _decoder;
    private PushClient? _push;
    private string? _watchingAccountId;
    private BroadcastInfo? _watchingShareInfo;
    private string? _watchingPartyId;
    private bool _connectingShare;

    // Account and data state
    private string _myAccountId = "";
    private List<Friend> _allFriends = [];
    private string? _selectedFriendAccountId;
    private readonly Dictionary<string, ActiveShare> _activeShares = new();
    private readonly HashSet<string> _requestedPreviews = new();
    private PartySummary? _currentParty;
    private readonly DispatcherTimer _refreshDebounce;

    // Activity feed and technical log
    private readonly System.Collections.ObjectModel.ObservableCollection<ActivityItemVm> _activity = new();

    // Video stats, quality and display mode
    private string? _preferredLayer; // null = Auto (the server picks based on the network)
    private int _framesThisSecond;
    private long _bytesThisSecond;
    private int _shareAudioPackets;
    private int _shareStatsTicks;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _volumeSaveTimer;
    private bool _theater;
    private FullscreenWindow? _fullscreen;
    private ShareAudioPlayer? _shareAudio;
    private PipWindow? _pip;

    // Friend profile shown in the side panel
    private FriendProfileVm? _profile;

    // Voice chat
    private PartyP2PVoice? _voice;
    private string? _voicePartyId;
    private bool _voiceBusy;

    public MainWindow()
    {
        InitializeComponent();
        Loc.Changed += ApplyLocalization;

        _refreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _refreshDebounce.Tick += (_, _) => { _refreshDebounce.Stop(); _ = RefreshListsAsync(); };

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => UpdateStatsTick();
        _volumeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _volumeSaveTimer.Tick += (_, _) => SaveStreamVolume();

        ActivityItemsControl.ItemsSource = _activity;
        try { VolumeSlider.Value = Math.Clamp(LocalStore.LoadVoiceDevices().StreamVolume, 0f, 1f) * 100; } catch { }
        ApplyLocalization();

        Loaded += async (_, _) =>
        {
            SessionLog.Write("app", "Finestra caricata");
            var args = Environment.GetCommandLineArgs();
            var playIdx = Array.IndexOf(args, "--play");
            if (playIdx >= 0 && playIdx + 1 < args.Length) { await PlayFileAsync(args[playIdx + 1]); return; }

            if (LocalStore.LoadTokens() is not null) await EnterAppAsync();
            else ShowLogin();
        };
    }

    private void ApplyLocalization()
    {
        LoginBrandText.Text = SidebarBrandText.Text = Loc.T("app.title");
        LangSystemButton.Content = Loc.T("lang.system");
        LangItButton.Content = Loc.T("lang.it");
        LangEnButton.Content = Loc.T("lang.en");
        HighlightLanguageButtons();

        LoginTitleText.Text = Loc.T("login.title");
        LoginSubtitleText.Text = Loc.T("login.subtitle");
        LoginCtaText.Text = Loc.T("login.cta");
        LoginCtaHintText.Text = Loc.T("login.ctaHint");
        ManualToggleText.Text = Loc.T("login.manual");
        ManualLabelText.Text = Loc.T("login.fieldLabel");
        NpssoBox.ToolTip = Loc.T("login.placeholder");
        ManualGoButton.Content = Loc.T("login.go");

        MembersHeaderText.Text = Loc.T("party.members");
        UpdateVoiceButtons();
        InviteButton.Content = Loc.T("party.invite");
        LeaveButton.Content = Loc.T("party.leave");
        ActivityHeaderText.Text = Loc.T("activity.title");
        ActivityEmptyText.Text = _activity.Count == 0 ? Loc.T("activity.empty") : "";
        SearchPlaceholder.Text = Loc.T("search.friends");
        System.Windows.Automation.AutomationProperties.SetName(SearchBox, SearchPlaceholder.Text);
        SettingsButton.ToolTip = Loc.T("settings.title");

        StatResLabel.Text = Loc.T("stat.resolution");
        StatFpsLabel.Text = Loc.T("stat.fps");
        StatBitrateLabel.Text = Loc.T("stat.bitrate");
        StatServerLabel.Text = Loc.T("stat.server");

        ScreenshotButton.ToolTip = Loc.T("video.screenshot");
        PipButton.ToolTip = Loc.T("video.pip");
        TheaterButton.ToolTip = Loc.T("video.theater");
        FullscreenButton.ToolTip = Loc.T("video.fullscreen");
        CloseVideoButton.ToolTip = Loc.T("video.close");
        UpdateQualityButtonText();

        TrophyTitleText.Text = Loc.T("friendPanel.trophyLevel");
        PlatinumLabelText.Text = Loc.T("friendPanel.platinum");
        GoldLabelText.Text = Loc.T("friendPanel.gold");
        SilverLabelText.Text = Loc.T("friendPanel.silver");
        BronzeLabelText.Text = Loc.T("friendPanel.bronze");
        ProfileInviteButton.Content = Loc.T("friendPanel.inviteToParty");
        ProfileCopyIdButton.Content = Loc.T("friendPanel.copyId");

        RefreshAccountFooterText();
        RebuildFriendsUi();
        BuildPartyUi(_currentParty);
        if (_profile is not null) RenderProfile(_profile);
    }

    private void HighlightLanguageButtons()
    {
        void Mark(Button b, bool on) => b.Background = on ? (Brush)FindResource("Accent") : Brushes.Transparent;
        Mark(LangSystemButton, Loc.Language == AppLanguage.System);
        Mark(LangItButton, Loc.Language == AppLanguage.It);
        Mark(LangEnButton, Loc.Language == AppLanguage.En);
    }

    private void LangSystem_Click(object sender, RoutedEventArgs e) => Loc.SetLanguage(AppLanguage.System);
    private void LangIt_Click(object sender, RoutedEventArgs e) => Loc.SetLanguage(AppLanguage.It);
    private void LangEn_Click(object sender, RoutedEventArgs e) => Loc.SetLanguage(AppLanguage.En);

    private void ShowLogin()
    {
        SessionLog.Write("accesso", "Schermata di login");
        LoginPanel.Visibility = Visibility.Visible;
        AppShell.Visibility = Visibility.Collapsed;
    }

    private async Task EnterAppAsync()
    {
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            _myAccountId = PsnAuth.GetAccountIdFromToken(tokens.AccessToken) ?? "";
        }
        catch (Exception ex)
        {
            SessionLog.Write("accesso", "Sessione PSN non disponibile: " + ex.GetType().Name);
            LoginErrorText.Text = Loc.F("login.failed", ex.Message);
            LoginErrorText.Visibility = Visibility.Visible;
            ShowLogin();
            return;
        }
        SessionLog.Write("accesso", "Sessione PSN attiva");
        LoginPanel.Visibility = Visibility.Collapsed;
        AppShell.Visibility = Visibility.Visible;
        RefreshAccountFooterText();
        await RefreshListsAsync();
        await StartPushListenerAsync();
    }

    private async void LoginCta_Click(object sender, RoutedEventArgs e)
    {
        LoginErrorText.Visibility = Visibility.Collapsed;
        LoginCtaButton.IsEnabled = false;
        try
        {
            var tokens = await SonyLoginWindow.ShowAndSignInAsync(this, ExchangeLoginAsync);
            if (tokens is not null) await CompleteLoginAsync(tokens);
        }
        catch (Exception ex) { ShowLoginError(ex); }
        finally { LoginCtaButton.IsEnabled = true; }
    }

    private void ManualToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = ManualPanel.Visibility != Visibility.Visible;
        ManualPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ManualChevron.RenderTransform = open ? new RotateTransform(90, 6, 6) : Transform.Identity;
    }

    private async void ManualGo_Click(object sender, RoutedEventArgs e)
    {
        var npsso = ExtractNpsso(NpssoBox.Text);
        if (npsso.Length == 0) return;
        ManualGoButton.IsEnabled = false;
        try { await DoLoginAsync(npsso); }
        finally { ManualGoButton.IsEnabled = true; }
    }

    private async Task DoLoginAsync(string npsso)
    {
        SessionLog.Write("accesso", "Login PSN richiesto");
        try
        {
            await CompleteLoginAsync(await ExchangeLoginAsync(npsso));
        }
        catch (Exception ex) { ShowLoginError(ex); }
    }

    private static async Task<PsnTokens> ExchangeLoginAsync(string npsso, CancellationToken ct = default)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        return await new PsnAuth(client, LocalStore.LoadOrCreateDuid()).LoginWithNpssoAsync(npsso, ct);
    }

    private async Task CompleteLoginAsync(PsnTokens tokens)
    {
        LocalStore.SaveTokens(tokens);
        NpssoBox.Clear();
        await EnterAppAsync();
    }

    private void ShowLoginError(Exception ex)
    {
        SessionLog.Write("accesso", "Login PSN fallito: " + ex.GetType().Name);
        LoginErrorText.Text = Loc.F("login.failed", ex.Message);
        LoginErrorText.Visibility = Visibility.Visible;
    }

    /// <summary>Accepts either the bare value or the JSON from /api/v1/ssocookie ({"npsso":"...","expires_in":...}).</summary>
    private static string ExtractNpsso(string input)
    {
        var text = input.Trim();
        if (text.StartsWith('{'))
        {
            try { return JsonNode.Parse(text)?["npsso"]?.GetValue<string>()?.Trim() ?? ""; }
            catch (System.Text.Json.JsonException) { return ""; }
        }
        return text.Trim('"');
    }

    private void RefreshAccountFooterText()
    {
        var mine = _allFriends.FirstOrDefault(f => f.AccountId == _myAccountId);
        MeStatusText.Text = Loc.T(_myAccountId.Length == 0 ? "account.none" : "account.connected");
        MeNameText.Text = mine?.OnlineId ?? "PlayStation Network";
        MeInitialsText.Text = mine is null ? "PS" : Palette.Initials(mine.OnlineId);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("PopupMenu") };
        var separator = (Style)FindResource("MenuSeparator");
        var saved = LocalStore.LoadVoiceDevices();

        menu.Items.Add(SectionHeader(Loc.T("settings.streamAudio")));
        var normal = new MenuItem
        {
            Header = Loc.T("settings.streamAudioNormal"),
            IsCheckable = true,
            IsChecked = saved.StreamCaptureDeviceId is null,
        };
        normal.Click += (_, _) => ChangeShareAudioOutput(null, null);
        menu.Items.Add(normal);

        List<(string Id, string Name)> captureOutputs;
        try { captureOutputs = ShareAudioPlayer.GetCaptureOutputs(); }
        catch (Exception ex) { AppendTechLog("[audio] " + ex.Message); captureOutputs = []; }
        foreach (var (id, name) in captureOutputs)
        {
            var item = new MenuItem
            {
                Header = Loc.F("settings.streamAudioCapture", name),
                IsCheckable = true,
                IsChecked = saved.StreamCaptureDeviceId == id,
            };
            item.Click += (_, _) => ChangeShareAudioOutput(id, name);
            menu.Items.Add(item);
        }
        if (saved.StreamCaptureDeviceId is { } storedId && !captureOutputs.Any(output => output.Id == storedId))
            menu.Items.Add(SectionHeader(Loc.T("settings.streamAudioMissing")));
        else if (captureOutputs.Count == 0)
            menu.Items.Add(SectionHeader(Loc.T("settings.streamAudioNoDevices")));
        menu.Items.Add(new Separator { Style = separator });

        menu.Items.Add(SectionHeader(Loc.T("settings.language")));
        foreach (var (lang, key) in new[] { (AppLanguage.System, "lang.system"), (AppLanguage.It, "lang.it"), (AppLanguage.En, "lang.en") })
        {
            var item = new MenuItem { Header = Loc.T(key), IsCheckable = true, IsChecked = Loc.Language == lang };
            item.Click += (_, _) => Loc.SetLanguage(lang);
            menu.Items.Add(item);
        }

        // Audio devices are saved by name, since indices change when devices are plugged in or removed.
        menu.Items.Add(new Separator { Style = separator });
        menu.Items.Add(SectionHeader(Loc.T("settings.mic")));
        var mics = SafeDevices(VoiceAudio.GetInputDevices);
        var currentMic = ResolveMicIndex(saved, mics);
        foreach (var (idx, name) in mics)
        {
            var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = idx == currentMic };
            item.Click += async (_, _) => await ChangeVoiceDevicesAsync(saved with { MicName = name });
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator { Style = separator });
        menu.Items.Add(SectionHeader(Loc.T("settings.speaker")));
        var speakers = SafeDevices(VoiceAudio.GetOutputDevices);
        var currentSpeaker = ResolveSpeakerIndex(saved, speakers);
        var def = new MenuItem { Header = Loc.T("settings.defaultDevice"), IsCheckable = true, IsChecked = currentSpeaker == -1 };
        def.Click += async (_, _) => await ChangeVoiceDevicesAsync(saved with { SpeakerName = null });
        menu.Items.Add(def);
        foreach (var (idx, name) in speakers)
        {
            var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = idx == currentSpeaker };
            item.Click += async (_, _) => await ChangeVoiceDevicesAsync(saved with { SpeakerName = name });
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator { Style = separator });
        var logout = new MenuItem { Header = Loc.T("logout"), Foreground = (Brush)FindResource("Danger") };
        logout.Click += async (_, _) => await LogoutAsync();
        menu.Items.Add(logout);

        menu.PlacementTarget = SettingsButton;
        menu.IsOpen = true;
    }

    private MenuItem SectionHeader(string text) => new()
    {
        Header = text,
        IsEnabled = false,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = (Brush)FindResource("TextDim"),
    };

    private static List<(int Index, string Name)> SafeDevices(Func<List<(int Index, string Name)>> get)
    {
        try { return get(); } catch { return []; }
    }

    private static int ResolveMicIndex(LocalStore.VoiceDevices saved, List<(int Index, string Name)> mics) =>
        mics.FirstOrDefault(m => m.Name == saved.MicName) is { Name: not null } found ? found.Index : 0;

    private static int ResolveSpeakerIndex(LocalStore.VoiceDevices saved, List<(int Index, string Name)> speakers) =>
        saved.SpeakerName is null ? -1
            : speakers.FirstOrDefault(s => s.Name == saved.SpeakerName) is { Name: not null } found ? found.Index : -1;

    private void UpdateVoiceButtons()
    {
        var inVoice = _voice is not null;
        VoiceButtonText.Text = Loc.T(inVoice ? "voice.leave" : "voice.join");
        MuteButton.Visibility = inVoice ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.Content = Loc.T(_voice?.Muted == true ? "voice.unmute" : "voice.mute");
        if (!inVoice) MicLevelDot.Fill = (Brush)FindResource("TextFaint");
    }

    private async void VoiceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceBusy) return;
        if (_voice is not null) { await StopVoiceAsync(); return; }
        if (_currentParty is null) return;
        await StartVoiceAsync(_currentParty.SessionId);
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_voice is null) return;
        _voice.Muted = !_voice.Muted;
        SessionLog.Write("voce", $"Microfono muto={_voice.Muted}");
        UpdateVoiceButtons();
    }

    private async Task StartVoiceAsync(string partyId)
    {
        _voiceBusy = true;
        VoiceButton.IsEnabled = false;
        try
        {
            LogActivity(Icons.Hd, Loc.T("voice.connecting"));
            var tokens = await LocalStore.GetFreshTokensAsync();
            var saved = LocalStore.LoadVoiceDevices();
            var mic = ResolveMicIndex(saved, SafeDevices(VoiceAudio.GetInputDevices));
            var speaker = ResolveSpeakerIndex(saved, SafeDevices(VoiceAudio.GetOutputDevices));
            SessionLog.Write("voce", $"Avvio party={partyId}; mic={mic} ({saved.MicName}); uscita={speaker} ({saved.SpeakerName})");
            // Direct P2P voice with each member, like the PS App (SDP offer sent via customMessage miranda:12).
            var voice = new PartyP2PVoice(partyId, tokens.AccessToken, _myAccountId, mic, speaker);
            if (SessionLog.IsEnabled) voice.Log += m => AppendTechLog("[voce] " + m);
            var micActive = 0;
            voice.MicLevel += level =>
            {
                var active = level > 0.08 ? 1 : 0;
                if (Interlocked.Exchange(ref micActive, active) == active) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_voice, voice))
                        MicLevelDot.Fill = active == 1 ? Palette.Online : (Brush)FindResource("TextFaint");
                });
            };
            voice.PeerStateChanged += (acc, state) => Dispatcher.BeginInvoke(() =>
            {
                var name = _currentParty?.MemberInfos.FirstOrDefault(m => m.AccountId == acc)?.OnlineId ?? acc;
                if (state == "connected") LogActivity(Icons.Hd, Loc.IsItalian ? "voce collegata" : "voice connected", who: name);
                else if (state is "failed") LogActivity(Icons.Hd, Loc.IsItalian ? "voce non riuscita" : "voice failed", who: name, error: true);
                else if (state == "closed" && ReferenceEquals(_voice, voice))
                    LogActivity(Icons.Hd, Loc.IsItalian ? "collegamento vocale chiuso" : "voice connection closed", who: name, error: true);
            });
            voice.BridgeStateChanged += state => Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_voice, voice)) return;
                if (state == "connecting")
                    LogActivity(Icons.Hd, Loc.T("voice.bridgeConnecting"));
                else if (state == "connected")
                    LogActivity(Icons.Hd, Loc.T("voice.bridgeConnected"));
                else if (state is "failed" or "closed")
                    LogActivity(Icons.Hd, Loc.T("voice.bridgeFailed"), error: true);
            });
            voice.StartAudio();
            _voice = voice;
            _voicePartyId = partyId;
            await voice.PublishVoiceStateAsync();
            await ConnectVoiceToMembersAsync();
        }
        catch (Exception ex)
        {
            LogActivity(Icons.Hd, Loc.F("voice.failed", ex.Message), error: true);
        }
        finally
        {
            _voiceBusy = false;
            VoiceButton.IsEnabled = true;
            UpdateVoiceButtons();
        }
    }

    /// <summary>Sends a P2P offer to every party member not yet connected (also called when someone joins).</summary>
    private async Task ConnectVoiceToMembersAsync()
    {
        if (_voice is null || _currentParty is null || _currentParty.SessionId != _voice.PartyId) return;
        foreach (var m in _currentParty.MemberInfos.Where(m => m.AccountId != _myAccountId))
        {
            try { await _voice.ConnectToAsync(m.AccountId, string.IsNullOrEmpty(m.Platform) ? "PS5" : m.Platform); }
            catch (Exception ex) { LogActivity(Icons.Hd, Loc.F("voice.failed", ex.Message), who: m.OnlineId, error: true); }
        }
    }

    private async Task StopVoiceAsync(bool quiet = false)
    {
        var voice = _voice; _voice = null; _voicePartyId = null;
        if (voice is not null)
        {
            try { await voice.DisposeAsync(); } catch { }
            if (!quiet) LogActivity(Icons.Hd, Loc.T("voice.left"));
        }
        UpdateVoiceButtons();
    }

    private async Task ChangeVoiceDevicesAsync(LocalStore.VoiceDevices devices)
    {
        SessionLog.Write("audio", $"Selezione mic={devices.MicName ?? "predefinito"}; uscita={devices.SpeakerName ?? "predefinita"}");
        LocalStore.SaveVoiceDevices(devices with { StreamVolume = (float)(VolumeSlider.Value / 100.0) });
        if (_voice is null || _voicePartyId is null) return;
        LogActivity(Icons.Hd, Loc.T("voice.restart"));
        var partyId = _voicePartyId;
        await StopVoiceAsync(quiet: true);
        await StartVoiceAsync(partyId);
    }

    private async Task LogoutAsync()
    {
        SessionLog.Write("accesso", "Logout richiesto");
        await StopVoiceAsync(quiet: true);
        await StopWatchingAsync();
        if (_push is not null) { try { await _push.DisposeAsync(); } catch { } _push = null; }
        LocalStore.ClearTokens();
        _myAccountId = "";
        _allFriends = []; _currentParty = null; _activity.Clear();
        ShowLogin();
    }

    private async Task RefreshListsAsync()
    {
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            _allFriends = await new FriendsService(tokens.AccessToken).GetFriendsAsync();
            RefreshAccountFooterText();
            RebuildFriendsUi();

            try
            {
                // Only parties on this device: the same account can be in a different party from the PS App.
                var parties = await new PartySessionClient(tokens.AccessToken)
                    .GetMyPartiesAsync(onlyDeviceUniqueId: LocalStore.LoadOrCreateDuid());
                var active = parties.OrderByDescending(p => p.CreatedTimestamp ?? 0).FirstOrDefault();
                await OnPartyChangedAsync(active);
            }
            catch (Exception ex) { LogActivity(Icons.Party, "party: " + ex.Message, error: true); }
        }
        catch (Exception ex) { LogActivity(Icons.Party, ex.Message, error: true); }
    }

    /// <summary>Applies the current party data. If the party changed (left, or joined another one) the previous state is reset.</summary>
    private async Task OnPartyChangedAsync(PartySummary? party)
    {
        var changed = _currentParty?.SessionId != party?.SessionId;
        _currentParty = party;
        SessionLog.Write("party", $"Sessione={party?.SessionId ?? "-"}; cambiata={changed}; membri={party?.MemberInfos.Count ?? 0}");
        if (changed)
        {
            _activeShares.Clear();
            _requestedPreviews.Clear();
            if (_watchingPartyId is not null && _watchingPartyId != party?.SessionId) await StopWatchingAsync();
            if (_voicePartyId is not null && _voicePartyId != party?.SessionId) await StopVoiceAsync();
        }
        BuildPartyUi(party);
        if (_voice is not null) await ConnectVoiceToMembersAsync();
    }

    private void RebuildFriendsUi()
    {
        var filter = SearchBox.Text?.Trim() ?? "";
        var filtered = filter.Length == 0 ? _allFriends
            : _allFriends.Where(f => f.OnlineId.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        var vms = filtered.Select(f => new FriendVm(f) { IsSelected = f.AccountId == _selectedFriendAccountId }).ToList();
        var groups = new List<FriendGroupVm>();
        var online = vms.Where(f => f.IsOnline).ToList();
        var offline = vms.Where(f => !f.IsOnline).ToList();
        if (online.Count > 0) groups.Add(new FriendGroupVm(Loc.F("friends.online", online.Count), online));
        if (offline.Count > 0) groups.Add(new FriendGroupVm(Loc.F("friends.offline", offline.Count), offline));
        FriendsItemsControl.ItemsSource = groups;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RebuildFriendsUi();
    }

    private void FriendRow_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not FriendVm f) return;
        _selectedFriendAccountId = f.AccountId;
        RebuildFriendsUi();
        OpenProfile(f.AccountId);
    }

    private async Task CreatePartyWithAsync(Friend friend)
    {
        try
        {
            LogActivity(Icons.Party, Loc.F("party.creating", friend.OnlineId));
            var tokens = await LocalStore.GetFreshTokensAsync();
            var client = new PartySessionClient(tokens.AccessToken);
            var partyId = await client.CreatePrivatePartyAsync(friend.AccountId);
            // The PS App sets customData4 with the capability flag right after creating a party.
            // Without it the PS5 seems to publish only the share preview and not the connection info
            // (not fully confirmed).
            try
            {
                await client.PatchMeAsync(partyId, new System.Text.Json.Nodes.JsonObject
                {
                    ["customData4"] = PartySessionClient.BuildCustomData4(),
                });
            }
            catch (Exception ex) { AppendTechLog("[party] customData4 non aggiornato: " + ex.Message); }
            LogActivity(Icons.Invite, Loc.F("party.created", friend.OnlineId));
            await RefreshListsAsync();
        }
        catch (Exception ex) { LogActivity(Icons.Party, Loc.F("party.createFailed", ex.Message), error: true); }
    }

    private async void InviteButton_Click(object sender, RoutedEventArgs e)
    {
        var friend = _allFriends.FirstOrDefault(f => f.AccountId == _selectedFriendAccountId);
        if (friend is null) return;
        if (_currentParty is null) { await CreatePartyWithAsync(friend); return; }
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            await new PartySessionClient(tokens.AccessToken).InviteAsync(_currentParty.SessionId, [friend.AccountId]);
            LogActivity(Icons.Invite, Loc.F("party.created", friend.OnlineId));
        }
        catch (Exception ex) { LogActivity(Icons.Invite, ex.Message, error: true); }
    }

    private async void LeaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentParty is null) return;
        if (MessageBox.Show(Loc.T("party.leaveConfirmTitle"), Loc.T("party.leave"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        SessionLog.Write("party", $"Uscita richiesta sessione={_currentParty.SessionId}");
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            await StopVoiceAsync(quiet: true);
            await new PartySessionClient(tokens.AccessToken).LeaveAsync(_currentParty.SessionId);
            await StopWatchingAsync();
            await OnPartyChangedAsync(null);
            await RefreshListsAsync();
        }
        catch (Exception ex) { LogActivity(Icons.Party, Loc.F("party.leaveFailed", ex.Message), error: true); }
    }

    private void BuildPartyUi(PartySummary? party)
    {
        if (party is null || party.MemberInfos.Count == 0)
        {
            PartyTitleText.Text = Loc.T("party.title.empty");
            PartySubtitleText.Visibility = Visibility.Collapsed;
            MembersSection.Visibility = Visibility.Collapsed;
            PartyActions.Visibility = Visibility.Collapsed;
            if (_voice is not null) _ = StopVoiceAsync();
            UpdatePlaceholder();
            return;
        }
        var vm = new PartyVm(party, _myAccountId);
        foreach (var m in vm.Members)
            if (_activeShares.ContainsKey(m.AccountId)) m.HasShareData = true;

        PartyTitleText.Text = vm.Title;
        PartySubtitleText.Text = vm.Subtitle;
        PartySubtitleText.Visibility = Visibility.Visible;
        MembersSection.Visibility = Visibility.Visible;
        PartyActions.Visibility = Visibility.Visible;
        InviteButton.Content = Loc.T("party.invite");
        MembersItemsControl.ItemsSource = vm.Members;
        UpdatePlaceholder();
    }

    private void UpdatePlaceholder()
    {
        if (_watchingAccountId is not null) return; // video is visible, no placeholder
        PlaceholderPanel.Visibility = Visibility.Visible;
        if (_currentParty is null || _currentParty.MemberInfos.Count == 0)
        {
            PlaceholderTitleText.Visibility = Visibility.Collapsed;
            PlaceholderText.Text = Loc.T("party.empty.text");
        }
        else
        {
            PlaceholderTitleText.Visibility = Visibility.Visible;
            PlaceholderTitleText.Text = Loc.T("video.waiting");
            PlaceholderText.Text = Loc.T("video.waitingText");
        }
    }

    private async Task StartPushListenerAsync()
    {
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            var push = new PushClient();
            if (SessionLog.IsEnabled) push.Log += m => AppendTechLog("[push] " + m);
            push.Message += n => Dispatcher.BeginInvoke(() => OnPushMessage(n));
            _push = push;
            await push.ConnectAsync(tokens.AccessToken);
        }
        catch (Exception ex) { LogActivity(Icons.Party, ex.Message, error: true); }
    }

    private void OnPushMessage(JsonNode n)
    {
        var dataType = n["dataType"]?.ToString() ?? n["method"]?.ToString() ?? "?";
        if (SessionLog.IsEnabled)
        {
            var details = (n["body"] as JsonObject)?["data"] as JsonObject;
            AppendTechLog($"[push] {dataType} sessione={details?["sessionId"]} membri={(details?["members"] as JsonArray)?.Count}");
        }

        if (dataType.Contains("customMessage", StringComparison.Ordinal))
        {
            if (_voice is { } voice) _ = HandleVoicePushAsync(voice, n);
            return;
        }

        var share = SessionPush.TryGetActiveShare(n);
        if (share is not null)
        {
            var isNew = !_activeShares.ContainsKey(share.StreamerAccountId);
            _activeShares[share.StreamerAccountId] = share;
            if (isNew) LogActivity(Icons.Hd, "dati della condivisione ricevuti", who: share.StreamerOnlineId);
            if (_watchingAccountId is null && !_connectingShare) _ = StartWatchingAsync(share);
            _refreshDebounce.Stop(); _refreshDebounce.Start();
            return;
        }

        var preview = SessionPush.TryGetSharePreview(n);
        if (preview is not null)
        {
            if (_requestedPreviews.Add(preview.PreviewId))
            {
                LogActivity(Icons.Share, "ha iniziato a condividere lo schermo", who: preview.StreamerOnlineId);
                // Same as tapping the preview in the PS App: asks the PS5 to switch to the real stream.
                if (_watchingAccountId is null && !_connectingShare)
                    _ = RequestWatchAsync(preview.PartySessionId, preview.StreamerAccountId, preview.StreamerOnlineId, preview.StreamerPlatform);
            }
            _refreshDebounce.Stop(); _refreshDebounce.Start();
            return;
        }

        if (dataType.EndsWith("customData1:updated", StringComparison.Ordinal)) HandleShareStopped(n);

        if (dataType.EndsWith("partySession:created", StringComparison.Ordinal)) LogActivity(Icons.Party, "party creato");
        else if (dataType.EndsWith("members:created", StringComparison.Ordinal))
            LogActivity(Icons.Join, Loc.IsItalian ? "è entrato nel party" : "joined the party", who: PushMemberName(n));
        else if (dataType.EndsWith("members:deleted", StringComparison.Ordinal))
            LogActivity(Icons.Join, Loc.IsItalian ? "è uscito dal party" : "left the party", who: PushMemberName(n));
        else if (dataType.EndsWith("partySession:deleted", StringComparison.Ordinal))
            LogActivity(Icons.Party, Loc.IsItalian ? "il party è stato chiuso" : "the party was closed");
        else if (dataType.EndsWith("owner:updated", StringComparison.Ordinal)) { /* picked up by the refresh */ }
        else if (dataType.EndsWith("voiceChatActivated:updated", StringComparison.Ordinal)) { /* picked up by the refresh */ }
        else if (dataType.EndsWith("isOnShareScreen:updated", StringComparison.Ordinal)) { /* handled via customData1 above */ }
        else return; // unknown dataType: technical log only

        _refreshDebounce.Stop(); _refreshDebounce.Start();
    }

    private static async Task HandleVoicePushAsync(PartyP2PVoice voice, JsonNode message)
    {
        try { await voice.HandlePushAsync(message); }
        catch (Exception ex) { SessionLog.Write("voce", "Gestione push fallita: " + ex); }
    }

    private static string? PushMemberName(JsonNode n) =>
        (n["body"]?["data"]?["members"] as System.Text.Json.Nodes.JsonArray)?.FirstOrDefault()?["onlineId"]?.ToString()
        ?? n["body"]?["data"]?["customProperties"]?["from"]?["onlineId"]?.ToString();

    private void LogActivity(string icon, string text, string? who = null, bool error = false)
    {
        SessionLog.Write(error ? "errore" : "attività", who is null ? text : $"{who}: {text}");
        var bg = error ? Color.FromRgb(0x3A, 0x1C, 0x1A) : Color.FromRgb(0x1E, 0x22, 0x33);
        var fg = error ? Color.FromRgb(0xFF, 0x9B, 0x90) : Color.FromRgb(0xAE, 0xB7, 0xC9);
        var b1 = new SolidColorBrush(bg); b1.Freeze();
        var b2 = new SolidColorBrush(fg); b2.Freeze();
        _activity.Insert(0, new ActivityItemVm(icon, b1, b2, who, text, DateTimeOffset.Now));
        while (_activity.Count > 60) _activity.RemoveAt(_activity.Count - 1);
        ActivityEmptyText.Text = "";
    }

    private static void AppendTechLog(string line) => SessionLog.Write("tecnico", line);

    private async Task StartWatchingAsync(ActiveShare share)
    {
        if (_connectingShare) return;
        _connectingShare = true;
        try
        {
            await StopWatchingAsync();
            LogActivity(Icons.Hd, Loc.F("video.connecting", share.StreamerOnlineId));
            var tokens = await LocalStore.GetFreshTokensAsync();
            var layer = _preferredLayer;
            var viewer = await ShareWatcher.StartAsync(share.Broadcast, share.PartySessionId, tokens.AccessToken,
                ConfigureViewer, SessionLog.IsEnabled ? m => AppendTechLog("[viewer] " + m) : null, preferredLayer: layer);
            _viewer = viewer;
            _watchingAccountId = share.StreamerAccountId;
            _watchingShareInfo = share.Broadcast;
            _watchingPartyId = share.PartySessionId;
            _ = SetWatchingQuietAsync(share.PartySessionId, share.StreamerAccountId);
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            ShowLiveBadge(share.StreamerOnlineId);
            VideoControlsBar.Visibility = Visibility.Visible;
            StatsRow.Visibility = Visibility.Visible;
            _statsTimer.Start();
            LogActivity(Icons.Hd, Loc.F("video.watching", share.StreamerOnlineId));
        }
        catch (Exception ex)
        {
            LogActivity(Icons.Share, Loc.T("video.connectFailed") + " (" + ex.Message + ")", error: true);
            await StopWatchingAsync();
        }
        finally { _connectingShare = false; }
    }

    private void ConfigureViewer(ShareScreenViewer viewer)
    {
        var decoder = new FfmpegH264Decoder();
        if (SessionLog.IsEnabled) decoder.Log += m => AppendTechLog("[decoder] " + m);
        decoder.FrameDecoded += OnFrameDecoded;
        _decoder = decoder;
        if (SessionLog.IsEnabled) viewer.Log += m => AppendTechLog("[viewer] " + m);
        viewer.EffectiveLayerChanged += layer => Dispatcher.BeginInvoke(() =>
        {
            UpdateQualityButtonText();
            var label = viewer.Profiles.FirstOrDefault(p => p.LayerId == layer)?.Label ?? layer;
            LogActivity(Icons.Hd, (Loc.IsItalian ? "qualità: " : "quality: ") + label);
        });

        var audio = new ShareAudioPlayer { Volume = (float)(VolumeSlider.Value / 100.0) };
        audio.PlaybackFailed += error => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_shareAudio, audio)) ShowShareAudioError(error);
        });
        _shareAudio = audio;
        ApplyShareAudioOutput(audio, LocalStore.LoadVoiceDevices());
        UpdateStreamMuteIcon();
        var recordAudioStats = SessionLog.IsEnabled;
        viewer.AudioPacket += (payload, _) =>
        {
            if (recordAudioStats) Interlocked.Increment(ref _shareAudioPackets);
            audio.Feed(payload);
        };

        viewer.VideoFrame += (frame, _) =>
        {
            Interlocked.Increment(ref _framesThisSecond);
            Interlocked.Add(ref _bytesThisSecond, frame.Length);
            decoder.Feed((byte[])frame.Clone());
        };
    }

    private async Task StopWatchingAsync()
    {
        _statsTimer.Stop();
        var viewer = _viewer; _viewer = null;
        var decoder = _decoder; _decoder = null;
        if (viewer is not null)
            SessionLog.Write("share", $"Fine visione: party={_watchingPartyId}, streamer={_watchingAccountId}");
        if (_watchingPartyId is not null) _ = SetWatchingQuietAsync(_watchingPartyId, null);
        _watchingAccountId = null; _watchingShareInfo = null; _watchingPartyId = null;
        try { if (viewer is not null) await viewer.DisposeAsync(); } catch { }
        try { decoder?.Dispose(); } catch { }
        VideoImage.Source = null;
        _bitmap = null;
        LiveBadge.Visibility = Visibility.Collapsed;
        VideoControlsBar.Visibility = Visibility.Collapsed;
        StatsRow.Visibility = Visibility.Collapsed;
        _pip?.SetSource(null);
        _fullscreen?.Close();
        var audio = _shareAudio; _shareAudio = null;
        try { audio?.Dispose(); } catch { }
        Interlocked.Exchange(ref _framesThisSecond, 0);
        Interlocked.Exchange(ref _bytesThisSecond, 0);
        Interlocked.Exchange(ref _shareAudioPackets, 0);
        _shareStatsTicks = 0;
        if (_theater) ToggleTheater();
        UpdatePlaceholder();
    }

    private void ShowLiveBadge(string onlineId)
    {
        LiveBadge.Visibility = Visibility.Visible;
        LiveInitialsText.Text = Palette.Initials(onlineId);
        LiveNameText.Text = onlineId;
        LiveMetaText.Text = Loc.T("video.live");
    }

    private async Task SetWatchingQuietAsync(string partyId, string? streamerAccountId)
    {
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            await new PartySessionClient(tokens.AccessToken).SetWatchingAsync(partyId, streamerAccountId);
        }
        catch (Exception ex) { AppendTechLog("[share] Watching non aggiornato: " + ex.Message); }
    }

    private void MemberWatch_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not PartyMemberVm m) return;
        if (_activeShares.TryGetValue(m.AccountId, out var share)) _ = StartWatchingAsync(share);
        else if (_currentParty is not null)
            _ = RequestWatchAsync(_currentParty.SessionId, m.AccountId, m.OnlineId, string.IsNullOrEmpty(m.Platform) ? "PS5" : m.Platform);
    }

    /// <summary>
    /// Asks the streamer to broadcast (customMessage miranda:12, see PartySessionClient.RequestWatchAsync),
    /// then waits for ConnectionInfo. It usually arrives via push within about 2 s; if the push is lost it is fetched from the server.
    /// </summary>
    private async Task RequestWatchAsync(string partyId, string streamerAccountId, string streamerOnlineId, string streamerPlatform)
    {
        try
        {
            LogActivity(Icons.Hd, Loc.F("video.connecting", streamerOnlineId));
            var tokens = await LocalStore.GetFreshTokensAsync();
            var client = new PartySessionClient(tokens.AccessToken);
            await client.RequestWatchAsync(partyId, _myAccountId, streamerAccountId, streamerPlatform);
            AppendTechLog("[share] richiesta di visione inviata a " + streamerOnlineId);

            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(1000);
                if (_watchingAccountId is not null || _connectingShare) return; // connected (or connecting) via push
                foreach (var m in await client.GetMembersWithCustomDataAsync(partyId))
                {
                    if (m["accountId"]?.ToString() != streamerAccountId) continue;
                    if (SessionPush.TryParseActiveShare(m, partyId) is { } share)
                    {
                        _activeShares[share.StreamerAccountId] = share;
                        await StartWatchingAsync(share);
                        return;
                    }
                }
            }
            LogActivity(Icons.Share, Loc.T("video.connectFailed"), who: streamerOnlineId, error: true);
        }
        catch (Exception ex) { LogActivity(Icons.Share, Loc.T("video.connectFailed") + " (" + ex.Message + ")", error: true); }
    }

    /// <summary>The streamer's customData1 went back to "{}", so the share has ended.</summary>
    private void HandleShareStopped(JsonNode push)
    {
        if (push["body"]?["data"]?["members"] is not System.Text.Json.Nodes.JsonArray members) return;
        foreach (var m in members)
        {
            var acc = m?["accountId"]?.ToString();
            if (acc is null || !_activeShares.ContainsKey(acc)) continue;
            var cd = m!["customData1"]?.ToString() ?? "";
            if (cd is "" or "e30=") // base64 of "{}"
            {
                _activeShares.Remove(acc);
                LogActivity(Icons.Share, "ha fermato la condivisione", who: m["onlineId"]?.ToString());
                if (_watchingAccountId == acc) _ = StopWatchingAsync();
            }
        }
    }

    private void CloseVideo_Click(object sender, RoutedEventArgs e) => _ = StopWatchingAsync();

    private void UpdateStatsTick()
    {
        if (_watchingAccountId is null) return;
        var frames = Interlocked.Exchange(ref _framesThisSecond, 0);
        var kbps = Interlocked.Exchange(ref _bytesThisSecond, 0) * 8 / 1000.0;
        var audioPackets = Interlocked.Exchange(ref _shareAudioPackets, 0);
        StatFpsValue.Text = $"{frames} fps";
        StatBitrateValue.Text = $"{kbps:0} kbps";
        if (_bitmap is not null) StatResValue.Text = $"{_bitmap.PixelWidth} × {_bitmap.PixelHeight}";
        StatServerValue.Text = Palette.ServerLabel(_watchingShareInfo?.SignalingServerAddress);
        if (SessionLog.IsEnabled && _shareStatsTicks++ % 5 == 0)
            SessionLog.Write("share", $"Flusso ultimo secondo: {frames} frame video, {kbps:0} kbps, {audioPackets} pacchetti audio, qualità={_viewer?.EffectiveLayer}");
    }

    /// <summary>Button label showing the quality actually received ("Auto · 1080p" or "720p").</summary>
    private void UpdateQualityButtonText()
    {
        var profiles = _viewer?.Profiles ?? [];
        string Label(string? layer) => profiles.FirstOrDefault(p => p.LayerId == layer)?.Label ?? layer ?? "";
        var effective = _viewer?.EffectiveLayer ?? _viewer?.RequestedLayer;
        var eff = effective is null ? "" : Label(effective);
        QualityButton.Content = _preferredLayer is null
            ? (eff.Length > 0 ? "Auto · " + eff : "Auto")
            : Label(_preferredLayer);
        var min = profiles.FirstOrDefault();
        var max = profiles.LastOrDefault();
        QualityButton.ToolTip = Loc.T("video.quality") + (max is null || min is null ? "" : " · max " + max.Label + " · min " + min.Label);
    }

    /// <summary>Quality picker: Auto plus one row per layer (resolution, fps, bitrate), marking the highest, lowest and current one.</summary>
    private void Quality_Click(object sender, RoutedEventArgs e)
    {
        var profiles = _viewer?.Profiles ?? [];
        var effective = _viewer?.EffectiveLayer ?? _viewer?.RequestedLayer;
        var menu = new ContextMenu { Style = (Style)FindResource("PopupMenu") };
        if (profiles.Count > 0)
            menu.Items.Add(SectionHeader(Loc.T("video.quality") + " · max " + profiles[^1].Label + " · min " + profiles[0].Label));

        var auto = new MenuItem
        {
            Header = Loc.IsItalian ? "Auto (in base alla rete)" : "Auto (network-based)",
            IsCheckable = true,
            IsChecked = _preferredLayer is null,
        };
        auto.Click += async (_, _) => await ChangeQualityAsync(null);
        menu.Items.Add(auto);

        foreach (var p in profiles.Reverse())
        {
            var tags = new List<string>();
            if (p == profiles[^1]) tags.Add("max");
            if (p == profiles[0]) tags.Add("min");
            if (p.LayerId == effective) tags.Add(Loc.IsItalian ? "in uso" : "in use");
            var header = p.Label + "  ·  " + p.Fps + " fps  ·  "
                         + (p.BitrateKbps / 1000.0).ToString("0.#") + " Mbps"
                         + (tags.Count > 0 ? "   (" + string.Join(", ", tags) + ")" : "");
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = _preferredLayer == p.LayerId };
            var layer = p.LayerId;
            item.Click += async (_, _) => await ChangeQualityAsync(layer);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = QualityButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    private async Task ChangeQualityAsync(string? layer)
    {
        if (layer == _preferredLayer) return;
        SessionLog.Write("share", $"Qualità richiesta: {layer ?? "Auto"}");
        _preferredLayer = layer;
        UpdateQualityButtonText();
        if (_watchingAccountId is null || _watchingShareInfo is null || _watchingPartyId is null) return;
        var share = new ActiveShare(_watchingPartyId, _watchingAccountId, LiveNameText.Text, _watchingShareInfo);
        await StartWatchingAsync(share);
    }

    private void ChangeShareAudioOutput(string? captureDeviceId, string? name)
    {
        var saved = LocalStore.LoadVoiceDevices();
        if (saved.StreamCaptureDeviceId != captureDeviceId)
        {
            saved = saved with { StreamCaptureDeviceId = captureDeviceId, StreamVolume = (float)(VolumeSlider.Value / 100.0) };
            LocalStore.SaveVoiceDevices(saved);
        }
        if (_shareAudio is { } audio && !ApplyShareAudioOutput(audio, saved)) return;
        LogActivity(Icons.Share, name is null ? Loc.T("settings.streamAudioNormal") : Loc.F("settings.streamAudioCapture", name));
    }

    private bool ApplyShareAudioOutput(ShareAudioPlayer audio, LocalStore.VoiceDevices saved)
    {
        try
        {
            var speaker = saved.StreamCaptureDeviceId is null
                ? ResolveSpeakerIndex(saved, SafeDevices(VoiceAudio.GetOutputDevices))
                : -1;
            audio.SetOutput(speaker, saved.StreamCaptureDeviceId);
            return true;
        }
        catch (Exception ex)
        {
            ShowShareAudioError(ex);
            return false;
        }
    }

    private void ShowShareAudioError(Exception ex)
    {
        LogActivity(Icons.Share, Loc.T("video.audioUnavailable"), error: true);
        AppendTechLog("[audio] " + ex.Message);
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_shareAudio is not null) _shareAudio.Volume = (float)(e.NewValue / 100.0);
        if (!IsLoaded) return;
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
        UpdateStreamMuteIcon();
    }

    private void SaveStreamVolume()
    {
        _volumeSaveTimer.Stop();
        var saved = LocalStore.LoadVoiceDevices();
        LocalStore.SaveVoiceDevices(saved with { StreamVolume = (float)(VolumeSlider.Value / 100.0) });
    }

    private void StreamMute_Click(object sender, RoutedEventArgs e)
    {
        if (_shareAudio is null) return;
        _shareAudio.Muted = !_shareAudio.Muted;
        SessionLog.Write("share", $"Audio della condivisione muto={_shareAudio.Muted}");
        UpdateStreamMuteIcon();
    }

    private void UpdateStreamMuteIcon()
    {
        var muted = _shareAudio?.Muted == true || VolumeSlider.Value <= 0;
        StreamMuteIcon.Opacity = muted ? 0.45 : 1;
        StreamMuteButton.ToolTip = muted ? (Loc.IsItalian ? "Audio disattivato" : "Muted") : "Volume";
    }

    private async Task PlayFileAsync(string path)
    {
        try
        {
            var units = H264Sps.SplitAccessUnits(await File.ReadAllBytesAsync(path));
            var decoder = new FfmpegH264Decoder();
            decoder.FrameDecoded += OnFrameDecoded;
            _decoder = decoder;
            AppShell.Visibility = Visibility.Visible;
            LoginPanel.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            VideoControlsBar.Visibility = Visibility.Visible;
            StatsRow.Visibility = Visibility.Visible;
            foreach (var u in units) { decoder.Feed(u); await Task.Delay(33); }
        }
        catch (Exception ex) { LogActivity(Icons.Hd, ex.Message, error: true); }
    }

    private void OnFrameDecoded(byte[] bgra, int width, int height)
    {
        lock (_frameLock)
        {
            if (_pending is null || _pending.Length != bgra.Length) _pending = new byte[bgra.Length];
            Buffer.BlockCopy(bgra, 0, _pending, 0, bgra.Length);
            _pendingW = width; _pendingH = height;
        }
        if (Interlocked.Exchange(ref _renderQueued, 1) == 0) Dispatcher.BeginInvoke(Render);
    }

    private void Render()
    {
        try
        {
            lock (_frameLock)
            {
                if (_pending is null) return;
                if (_bitmap is null || _bitmap.PixelWidth != _pendingW || _bitmap.PixelHeight != _pendingH)
                {
                    _bitmap = new WriteableBitmap(_pendingW, _pendingH, 96, 96, PixelFormats.Bgra32, null);
                    VideoImage.Source = _bitmap;
                    _pip?.SetSource(_bitmap);
                    _fullscreen?.SetSource(_bitmap);
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, _pendingW, _pendingH), _pending, _pendingW * 4, 0);
            }
        }
        finally { Interlocked.Exchange(ref _renderQueued, 0); }
    }

    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_bitmap is null) return;
        var dir = Path.Combine(LocalStore.RepoRoot(), "out", "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(_bitmap));
        using (var fs = File.Create(path)) encoder.Save(fs);
        LogActivity(Icons.Hd, Loc.F("video.screenshotSaved", path));
    }

    private void Pip_Click(object sender, RoutedEventArgs e)
    {
        if (_pip is not null) { _pip.Close(); _pip = null; return; }
        _pip = new PipWindow();
        _pip.SetSource(_bitmap);
        _pip.RequestClose += () => { _pip?.Close(); _pip = null; };
        _pip.Closed += (_, _) => _pip = null;
        _pip.Show();
    }

    private void Theater_Click(object sender, RoutedEventArgs e) => ToggleTheater();

    private void ToggleTheater()
    {
        _theater = !_theater;
        SidebarColumn.Width = _theater ? new GridLength(0) : GridLength.Auto;
        ActivityColumn.Width = _theater ? new GridLength(0) : GridLength.Auto;
        SidebarBorder.Visibility = ActivityBorder.Visibility = _theater ? Visibility.Collapsed : Visibility.Visible;
        TheaterButton.Background = _theater ? (Brush)FindResource("Accent") : Brushes.Transparent;
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>Video only, fullscreen in a separate window (Esc, F or double click to exit).</summary>
    private void ToggleFullscreen()
    {
        if (_fullscreen is not null) { _fullscreen.Close(); return; }
        if (_bitmap is null) return;
        _fullscreen = new FullscreenWindow(this);
        _fullscreen.SetSource(_bitmap);
        _fullscreen.Closed += (_, _) =>
        {
            SessionLog.Write("share", "Uscita da schermo intero");
            _fullscreen = null;
            Activate();
        };
        _fullscreen.Show();
        SessionLog.Write("share", "Schermo intero aperto");
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && _watchingAccountId is not null) ToggleFullscreen();
    }

    private void MemberName_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not PartyMemberVm m) return;
        OpenProfile(m.AccountId);
    }

    private void OpenProfile(string accountId)
    {
        var data = _allFriends.FirstOrDefault(f => f.AccountId == accountId);
        if (data is null)
        {
            var mi = _currentParty?.MemberInfos.FirstOrDefault(m => m.AccountId == accountId);
            if (mi is not null) data = new Friend(mi.AccountId, mi.OnlineId, null, "", mi.Platform);
        }
        if (data is null) return;
        var isSharing = _activeShares.ContainsKey(accountId);
        _profile = new FriendProfileVm(data, accountId, isSharing);
        RenderProfile(_profile);
        ProfileBackdrop.Visibility = ProfileDrawer.Visibility = Visibility.Visible;
        _ = LoadTrophyAsync(_profile);
    }

    private void RenderProfile(FriendProfileVm p)
    {
        ProfileAvatarBorder.Background = Palette.AvatarBackground(p.AccountId);
        ProfileInitialsText.Text = p.Initials;
        ProfileInitialsText.Foreground = Palette.AvatarForeground(p.AccountId);
        ProfileNameText.Text = p.OnlineId;
        ProfileAboutText.Visibility = p.HasAboutMe ? Visibility.Visible : Visibility.Collapsed;
        ProfileAboutText.Text = p.AboutMe;
        ProfileStatusDot.Fill = p.StatusDot;
        ProfileStatusText.Text = p.StatusLine;
        ProfilePlatformText.Text = p.PlatformLine;
        ProfilePrimaryButton.Content = p.PrimaryActionText;
        ProfileInviteButton.Content = Loc.T("friendPanel.inviteToParty");
        ProfileCopyIdButton.Content = Loc.T("friendPanel.copyId");
        TrophySection.Visibility = p.HasTrophy ? Visibility.Visible : Visibility.Collapsed;
        if (p.HasTrophy)
        {
            TrophyLevelText.Text = p.TrophyLevel.ToString();
            TrophyProgressBar.Width = 320 * Math.Clamp(p.TrophyProgress, 0, 100) / 100.0;
            PlatinumCountText.Text = p.Platinum.ToString();
            GoldCountText.Text = p.Gold.ToString();
            SilverCountText.Text = p.Silver.ToString();
            BronzeCountText.Text = p.Bronze.ToString();
        }
    }

    private async Task LoadTrophyAsync(FriendProfileVm p)
    {
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            var accountIdForApi = p.AccountId == _myAccountId ? "me" : p.AccountId;
            var trophy = await new PsnClient(tokens.AccessToken).GetTrophySummaryAsync(accountIdForApi);
            if (_profile == p) { p.SetTrophy(trophy); RenderProfile(p); }
        }
        catch (Exception) { /* privacy or permissions: the section stays hidden, no error shown */ }
    }

    private void ProfileClose_Click(object sender, RoutedEventArgs e) => CloseProfile();
    private void ProfileBackdrop_Click(object sender, MouseButtonEventArgs e) => CloseProfile();

    private void CloseProfile()
    {
        _profile = null;
        ProfileBackdrop.Visibility = ProfileDrawer.Visibility = Visibility.Collapsed;
    }

    private async void ProfilePrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        if (_profile.IsSharing && _activeShares.TryGetValue(_profile.AccountId, out var share))
        {
            CloseProfile();
            await StartWatchingAsync(share);
        }
        else
        {
            var friend = _profile.Data;
            CloseProfile();
            await CreatePartyWithAsync(friend);
        }
    }

    private async void ProfileInvite_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _currentParty is null) return;
        try
        {
            var tokens = await LocalStore.GetFreshTokensAsync();
            await new PartySessionClient(tokens.AccessToken).InviteAsync(_currentParty.SessionId, [_profile.AccountId]);
            LogActivity(Icons.Invite, Loc.F("party.created", _profile.OnlineId));
        }
        catch (Exception ex) { LogActivity(Icons.Invite, ex.Message, error: true); }
    }

    private void ProfileCopyId_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try { Clipboard.SetText(_profile.AccountId); LogActivity(Icons.Party, Loc.T("friendPanel.copied")); } catch { }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        SessionLog.Write("app", "Chiusura finestra richiesta");
        if (_volumeSaveTimer.IsEnabled) SaveStreamVolume();
        await StopVoiceAsync(quiet: true);
        await StopWatchingAsync();
        if (_push is not null) { try { await _push.DisposeAsync(); } catch { } }
        _pip?.Close();
    }
}
