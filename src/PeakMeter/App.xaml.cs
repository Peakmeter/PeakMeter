using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AionMeter.Core.Capture;
using AionMeter.Core.Combat;
using AionMeter.Core.Demo;
using AionMeter.Core.Events;
using AionMeter.Core.Game;
using AionMeter.Core.Storage;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace PeakMeter;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _showSignal;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _clickItem;
    private Hotkeys? _hotkeys;
    private Overlay? _overlay;
    private LogsWindow? _logs;
    private TimersWindow? _timers;
    private EnergyWindow? _energy;

    /// <summary>"1.8.0" — from the build.</summary>
    public static string Version { get; } = typeof(App).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    /// <summary>One line shown after an update.</summary>
    private const string WhatsNew = "Season 2: neue Dungeons (Submerged Life Temple u. a.), Bosse und Brawler-Skills";
    private const string WhatsNewEn = "Season 2: new dungeons (Submerged Life Temple and more), bosses and Brawler skills";

    /// <summary>Ko-fi page for donations; the tray item and the settings button use it once it is filled in.</summary>
    public const string KofiUrl = "https://ko-fi.com/peakmeter";

    /// <summary>"owner/repo" on GitHub: releases there are the updates. Empty = no update checks.</summary>
    public const string GitHubRepo = "Peakmeter/PeakMeter";

    public static string GitHubUrl => GitHubRepo.Length > 0 ? $"https://github.com/{GitHubRepo}" : "";

    public Updater? Updater { get; private set; }
    private Forms.ToolStripMenuItem? _updateItem;

    public Meter Meter { get; private set; } = null!;
    public Settings Settings { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One meter at a time: starting it again just brings the overlay back.
        var p = Array.IndexOf(e.Args, "--profile");
        if (p >= 0 && p + 1 < e.Args.Length) global::PeakMeter.Settings.UseProfile(e.Args[p + 1]);

        // PeakMeter installs itself (no script): the updater starts the new exe with --install-update, and a double click
        // on PeakMeter.exe in the unzipped folder offers to install it.
        if (e.Args.Contains("--install-update"))
        {
            var w = Array.IndexOf(e.Args, "--wait");
            var pid = w >= 0 && w + 1 < e.Args.Length && int.TryParse(e.Args[w + 1], out var n) ? n : 0;
            Installer.Install(pid, startAfter: true);
            Shutdown();
            return;
        }
        // Without its data folder the meter knows no bosses or dungeons (numbers instead of names, a second boss never
        // starts a new fight). That happens when only PeakMeter.exe was dragged to the desktop or started from the ZIP.
        if (!Installer.HasData(AppContext.BaseDirectory))
        {
            if (!Installer.IsInstalledCopy() && Installer.HasData(Installer.Dir) && File.Exists(Installer.InstalledExe))
            {
                // A complete installed copy exists: start that one instead.
                Process.Start(new ProcessStartInfo(Installer.InstalledExe) { UseShellExecute = false, WorkingDirectory = Installer.Dir });
            }
            else
            {
                L.Use(global::PeakMeter.Settings.Load().Language, AppContext.BaseDirectory);
                System.Windows.MessageBox.Show(
                    L.S("Der Ordner „data“ fehlt neben PeakMeter.exe – so kennt der Meter keine Bosse und Dungeons.\n\nBitte die ZIP komplett entpacken (Rechtsklick auf die ZIP → „Alle extrahieren“) und im entpackten Ordner PeakMeter.exe doppelklicken. Nur die exe allein zu kopieren reicht nicht.",
                        "The \"data\" folder next to PeakMeter.exe is missing – without it the meter knows no bosses or dungeons.\n\nPlease unzip the whole ZIP (right-click the ZIP → \"Extract All\") and double-click PeakMeter.exe in the unzipped folder. Copying only the exe is not enough."),
                    "PeakMeter", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown();
            return;
        }
        Installer.CleanUp();
        if (global::PeakMeter.Settings.Profile.Length == 0 && !e.Args.Contains("--demo") && !e.Args.Contains("--restart") &&
            !Installer.IsInstalledCopy() && OfferInstall())
        {
            Shutdown();
            return;
        }

        _single = new Mutex(true, @"Local\PeakMeter.Single" + global::PeakMeter.Settings.Profile, out var first);
        if (!first && e.Args.Contains("--restart"))
        {
            try { first = _single.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\PeakMeter.Show" + global::PeakMeter.Settings.Profile, out var h)) using (h) h.Set();
            Shutdown();
            return;
        }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PeakMeter.Show" + global::PeakMeter.Settings.Profile);
        ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(() => SetVisible(true)), null, -1, false);

        // --- Keep the game first --------------------------------------------------------------------------------
        // Software rendering: a small overlay redrawn a few times a second costs almost nothing on the CPU and
        // keeps the graphics card entirely for the game. Below-normal priority: Windows always serves the game first.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata(20));
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

        DispatcherUnhandledException += (_, ex) => ex.Handled = true;

        Settings = Settings.Load();
        SkillIcons.Init(Path.Combine(AppContext.BaseDirectory, "data"));
        L.Use(Settings.Language, Path.Combine(AppContext.BaseDirectory, "data"));
        if (!Settings.RememberClickThrough) Settings.ClickThrough = false;
        if (Settings.Region == "na") Settings.Region = "nae"; // before 1.18 NA was one choice
        Meter = new Meter(Settings, demo: e.Args.Contains("--demo"), saveDemo: e.Args.Contains("--save-demo"));

        // After a ranked kill: your place, and a click opens that boss's list.
        // A short line in the meter after each gather: what came out and today's total of it.
        Meter.Gathering.Gathered += (item, qty, total) => Dispatcher.BeginInvoke(() =>
        {
            if (_overlay is { IsVisible: true }) _overlay.ShowNote($"⛏ {Gathering.NameOf(item)} +{qty} · {L.S("heute", "today")} {total}", 5_000);
        });
        Meter.Gathering.Crafted += (item, qty, crafts) => Dispatcher.BeginInvoke(() =>
        {
            if (_overlay is { IsVisible: true }) _overlay.ShowNote($"⚒ {Gathering.NameOf(item)} +{qty} · {L.S($"heute {crafts}× hergestellt", $"{crafts} crafts today")}", 5_000);
        });
        Meter.Gathering.CraftLevelUp += level => Dispatcher.BeginInvoke(() =>
        {
            if (_overlay is { IsVisible: true }) _overlay.ShowNote(L.S($"⚒ Handwerk: Stufe {level} erreicht!", $"⚒ Crafting: level {level} reached!"), 8_000);
        });
        Meter.RankingPlaced += (p, cls) => Dispatcher.BeginInvoke(() =>
        {
            var (title, detail) = Ranking.Describe(p, cls);
            var url = Ranking.PageUrl(Settings.Region, p.Boss, p.Metric);
            Notify(title, detail, "rank", () =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            });
        });

        _overlay = new Overlay(this);
        new WindowInteropHelper(_overlay).EnsureHandle();
        if (Settings.Visible) _overlay.Show();

        _hotkeys = new Hotkeys(new WindowInteropHelper(_overlay).Handle);
        RegisterHotkeys();

        CreateTray();

        // Updates from GitHub releases: a banner to click, or installed by itself once the game is closed.
        Updater = new Updater(Settings);
        Updater.Available += v => Dispatcher.BeginInvoke(() =>
        {
            if (_updateItem is not null)
            {
                _updateItem.Text = L.S($"Update auf v{v} installieren", $"Install update v{v}");
                _updateItem.Visible = true;
            }
            var text = Settings.AutoUpdate
                ? L.S("Wird installiert, wenn Aion 2 zu ist. Klick = jetzt", "Installs when AION 2 is closed. Click = now")
                : L.S("Klicken zum Installieren", "Click to install");
            Toasts.Show($"PeakMeter v{v}", text, "update", 20, () => _ = Updater.Install());
        });
        Updater.Status += s => Dispatcher.BeginInvoke(() => Toasts.Show("PeakMeter", s, "update", 6));
        Meter.Timers.Alert += OnEventAlert;

        // Just updated: say so once, with what is new (no sound).
        if (Settings.LastVersion != Version)
        {
            Settings.LastVersion = Version;
            Settings.Save();
            Toasts.Show(L.S($"Aktualisiert auf v{Version}", $"Updated to v{Version}"), L.S("Neu: ", "New: ") + L.S(WhatsNew, WhatsNewEn), "update", 12);
        }
        // Ranking and legion sharing are on by default: say so once, and a click opens the settings to turn them off.
        if (!Settings.SharingNoticeShown && !e.Args.Contains("--demo"))
        {
            Settings.SharingNoticeShown = true;
            Settings.Save();
            Toasts.Show(L.S("Ranking & Legionen sind an", "Ranking & legions are on"),
                L.S("Deine Boss-Kills und Legionen in der Nähe gehen auf die PeakMeter-Website. Klick = Einstellungen zum Ausschalten.",
                    "Your boss kills and nearby legions go to the PeakMeter website. Click = settings to turn it off."),
                "update", 20, ShowSettings);
        }
        // No desktop shortcut (started from the unzipped folder, or the installer was stopped): offer one, once.
        if (!Settings.ShortcutOffered && !e.Args.Contains("--demo") && DesktopShortcut.Missing())
        {
            Settings.ShortcutOffered = true;
            Settings.Save();
            Toasts.Show(L.S("Keine Desktop-Verknüpfung", "No desktop shortcut"),
                L.S("Klick = PeakMeter auf den Desktop legen", "Click = put PeakMeter on the desktop"), "update", 20, () =>
                    Toasts.Show("PeakMeter", DesktopShortcut.Create()
                        ? L.S("Liegt jetzt auf dem Desktop und im Startmenü.", "Now on the desktop and in the start menu.")
                        : L.S("Ging nicht – Rechtsklick auf PeakMeter.exe → Senden an → Desktop.", "Didn't work – right-click PeakMeter.exe → Send to → Desktop."), "update", 8));
        }
        Meter.Start();
        if (e.Args.Contains("--demo")) Meter.StartDemo();
        if (e.Args.Contains("--step-back")) // test aid: show the previous fight in the meter
            new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(4), System.Windows.Threading.DispatcherPriority.Background,
                (t, _) => { ((System.Windows.Threading.DispatcherTimer)t!).Stop(); _overlay?.StepBack(); }, Dispatcher).Start();
        if (e.Args.Contains("--shots")) // test aid for screenshots: after the demo fight, open the windows worth showing
            new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(90), System.Windows.Threading.DispatcherPriority.Background,
                (t, _) => { ((System.Windows.Threading.DispatcherTimer)t!).Stop(); ShowPets(); ShowLogs(); ShowSettings(); }, Dispatcher).Start();
        if (e.Args.Contains("--buffs")) // test aid: after the demo fight, open the logs on the buff view
            new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(90), System.Windows.Threading.DispatcherPriority.Background,
                (t, _) => { ((System.Windows.Threading.DispatcherTimer)t!).Stop(); ShowLogs(); _logs?.ShowBuffView(); }, Dispatcher).Start();
        if (e.Args.Contains("--open-all"))
        {
            ShowTimers(); ShowLogs(); ShowEnergy(); ShowGearProbe(); ShowTickets(); ShowSettings(); ShowTicketProbe(); ShowServerProbe();
            Notify(L.S("Shugo-Festival", "Shugo Festival"), L.S("startet in 1 Min", "starts in 1 min"), "shugo");
            Notify(L.S("Luftangriff / Dimensionsinvasion", "Air raid / Dimensional invasion"), L.S("startet in 1 Min", "starts in 1 min"), "invasion");
            Notify("Watcher Kaira", L.S("spawnt in 2 Min", "respawns in 2 min"), "boss");
        }
    }

    /// <summary>The three shortcuts from the settings; returns the ones another program already uses.</summary>
    public List<string> RegisterHotkeys()
    {
        var failed = new List<string>();
        if (_hotkeys is null) return failed;
        _hotkeys.UnregisterAll();
        if (!_hotkeys.Register(Settings.HotkeyToggle, () => SetVisible(!_overlay!.IsVisible))) failed.Add(Settings.HotkeyToggle);
        if (!_hotkeys.Register(Settings.HotkeyReset, Meter.Reset)) failed.Add(Settings.HotkeyReset);
        if (!_hotkeys.Register(Settings.HotkeyClickThrough, ToggleClickThrough)) failed.Add(Settings.HotkeyClickThrough);
        if (Settings.HotkeyCopy.Length > 0 && !_hotkeys.Register(Settings.HotkeyCopy, () => _overlay?.CopySummary())) failed.Add(Settings.HotkeyCopy);
        return failed;
    }

    /// <summary>
    /// Started from somewhere other than the install folder: offer to install (once per folder). True when the installed
    /// copy was started and this one should end.
    /// </summary>
    private static bool OfferInstall()
    {
        var s = global::PeakMeter.Settings.Load();
        L.Use(s.Language, Path.Combine(AppContext.BaseDirectory, "data"));
        if (Installer.RunsFromTemp())
        {
            System.Windows.MessageBox.Show(
                L.S("PeakMeter läuft direkt aus der ZIP-Datei.\n\nBitte erst entpacken: Rechtsklick auf die ZIP → „Alle extrahieren“, dann im entpackten Ordner PeakMeter.exe doppelklicken.",
                    "PeakMeter is running straight from the ZIP file.\n\nPlease unzip it first: right-click the ZIP → \"Extract All\", then double-click PeakMeter.exe in the unzipped folder."),
                "PeakMeter", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        var here = Path.GetFullPath(AppContext.BaseDirectory);
        if (string.Equals(s.InstallDeclinedFor, here, StringComparison.OrdinalIgnoreCase)) return false;
        var update = File.Exists(Installer.InstalledExe);
        var answer = System.Windows.MessageBox.Show(
            update
                ? L.S("PeakMeter ist schon installiert. Mit dieser Version ersetzen?\n\nDeine Einstellungen und Kämpfe bleiben erhalten.\n\nNein = nur aus diesem Ordner starten.",
                      "PeakMeter is already installed. Replace it with this version?\n\nYour settings and fights are kept.\n\nNo = just run it from this folder.")
                : L.S(@"PeakMeter installieren?

Kopiert PeakMeter nach %LocalAppData%\Programs\PeakMeter (ohne Admin-Rechte) und legt es auf den Desktop und ins Startmenü.

Nein = nur aus diesem Ordner starten.".ReplaceLineEndings("\n"),
                      @"Install PeakMeter?

Copies PeakMeter to %LocalAppData%\Programs\PeakMeter (no admin rights) and puts it on the desktop and in the start menu.

No = just run it from this folder.".ReplaceLineEndings("\n")),
            "PeakMeter", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            s.InstallDeclinedFor = here;
            s.Save();
            return false;
        }
        if (!Installer.Install(0, startAfter: true))
        {
            System.Windows.MessageBox.Show(
                L.S("PeakMeter konnte nicht installiert werden. Bitte laufendes PeakMeter beenden und nochmal versuchen.",
                    "PeakMeter could not be installed. Please close the running PeakMeter and try again."),
                "PeakMeter", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!LiveCapture.IsNpcapInstalled())
        {
            System.Windows.MessageBox.Show(
                L.S("Installiert! Es fehlt noch Npcap (kostenlos, auch von Wireshark genutzt). Die Download-Seite öffnet sich jetzt: Npcap mit den Standard-Einstellungen installieren, danach PeakMeter vom Desktop starten.",
                    "Installed! Npcap is still missing (free, also used by Wireshark). Its download page opens now: install Npcap with the default settings, then start PeakMeter from the desktop."),
                "PeakMeter", MessageBoxButton.OK, MessageBoxImage.Information);
            try { Process.Start(new ProcessStartInfo("https://npcap.com/#download") { UseShellExecute = true }); } catch { }
        }
        return true;
    }

    /// <summary>Starts a fresh PeakMeter (after a language change) and ends this one.</summary>
    public void Restart()
    {
        Settings.Save();
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        Shutdown();
    }

    private SettingsWindow? _settingsWindow;

    public void ShowSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(this);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        _settingsWindow.Activate();
    }

    /// <summary>The overlay re-reads display settings (rows, opacity, …).</summary>
    public void SettingsChanged() => _overlay?.ApplySettings();

    public void SetVisible(bool visible)
    {
        if (_overlay is null) return;
        if (visible) _overlay.Show(); else _overlay.Hide();
        Settings.Visible = visible;
        Settings.Save();
    }

    public void ToggleClickThrough()
    {
        Settings.ClickThrough = !Settings.ClickThrough;
        _overlay?.ApplyClickThrough();
        if (_clickItem is not null) _clickItem.Checked = Settings.ClickThrough;
        Settings.Save();
        _tray?.ShowBalloonTip(1500, "PeakMeter",
            Settings.ClickThrough ? L.S("Durchklicken an – Strg+Shift+L zum Ausschalten", "Click-through on – press the hotkey again to turn it off") : L.S("Durchklicken aus", "Click-through off"), Forms.ToolTipIcon.None);
    }

    private long _lastAlert = -10_000;

    private void OnEventAlert(EventState e, int minutes) =>
        Notify(e.Def.DisplayName, minutes <= 0 ? L.S("startet jetzt", "starts now") : L.S($"startet in {minutes} Min", $"starts in {minutes} min"), EventIcons.ForEvent(e.Def.Id));

    /// <summary>Watched world bosses about to respawn (called once a second by the overlay's clock).</summary>
    public void CheckBossAlerts()
    {
        foreach (var t in Meter.Bosses.TakeDueAlerts(DateTimeOffset.Now, Settings.BossLeadMin))
        {
            var minutes = t.NextSpawn is { } next ? (int)Math.Ceiling((next - DateTimeOffset.Now).TotalMinutes) : 0;
            var name = Meter.BossName(t.NpcCode);
            Notify(name, minutes <= 0 ? L.S("ist wieder da", "is back") : L.S($"spawnt in {minutes} Min", $"respawns in {minutes} min"), "boss");
        }
    }

    /// <summary>One soft chime and a card sliding in at the right (or the banner in the meter, if cards are off).</summary>
    public void Notify(string title, string detail = "", string kind = "info", Action? onClick = null)
    {
        // Events starting together (e.g. Shugo and a rift at :00): one chime, the cards stack.
        var now = Environment.TickCount64;
        if (now - _lastAlert >= 3000) Chime.Play(Settings.SoundVolume);
        _lastAlert = now;
        if (Settings.Toasts) Toasts.Show(title, detail, kind, Settings.ToastSeconds, onClick);
        else
        {
            var text = detail.Length > 0 ? $"{title} – {detail}" : title;
            if (_overlay is { IsVisible: true }) _overlay.ShowAlert(text);
            else _tray?.ShowBalloonTip(5000, "PeakMeter", text, Forms.ToolTipIcon.None);
        }
    }

    public void ShowLogs()
    {
        if (_logs is null)
        {
            _logs = new LogsWindow(Meter);
            _logs.Closed += (_, _) => _logs = null;
            _logs.Show();
        }
        _logs.Activate();
    }

    public void ShowEnergy()
    {
        if (_energy is null)
        {
            _energy = new EnergyWindow(Meter, Settings);
            _energy.Closed += (_, _) => _energy = null;
            _energy.Show();
        }
        _energy.Activate();
    }

    private GearProbeWindow? _gearProbe;

    public void ShowGearProbe()
    {
        if (_gearProbe is null)
        {
            _gearProbe = new GearProbeWindow(Meter);
            _gearProbe.Closed += (_, _) => _gearProbe = null;
            _gearProbe.Show();
        }
        _gearProbe.Activate();
    }

    private TicketsWindow? _tickets;

    private GatherProbeWindow? _gatherProbe;

    public void ShowGatherProbe()
    {
        if (_gatherProbe is null)
        {
            _gatherProbe = new GatherProbeWindow(Meter);
            _gatherProbe.Closed += (_, _) => _gatherProbe = null;
            _gatherProbe.Show();
        }
        _gatherProbe.Activate();
    }

    private ServerProbeWindow? _serverProbe;

    public void ShowServerProbe()
    {
        if (_serverProbe is null)
        {
            _serverProbe = new ServerProbeWindow(Meter);
            _serverProbe.Closed += (_, _) => _serverProbe = null;
            _serverProbe.Show();
        }
        _serverProbe.Activate();
    }

    private TicketProbeWindow? _ticketProbe;

    public void ShowTicketProbe()
    {
        if (_ticketProbe is null)
        {
            _ticketProbe = new TicketProbeWindow(Meter);
            _ticketProbe.Closed += (_, _) => _ticketProbe = null;
            _ticketProbe.Show();
        }
        _ticketProbe.Activate();
    }

    private PetsWindow? _pets;

    public void ShowPets()
    {
        if (_pets is null)
        {
            _pets = new PetsWindow(Meter);
            _pets.Closed += (_, _) => _pets = null;
            _pets.Show();
        }
        _pets.Activate();
    }

    public void ShowTickets()
    {
        if (_tickets is null)
        {
            _tickets = new TicketsWindow(Meter, Settings);
            _tickets.Closed += (_, _) => _tickets = null;
            _tickets.Show();
        }
        _tickets.Activate();
    }

    public void ShowTimers()
    {
        if (_timers is null)
        {
            _timers = new TimersWindow(Meter, Settings);
            _timers.Closed += (_, _) => _timers = null;
            _timers.Show();
        }
        _timers.Activate();
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        menu.Items.Add(new Forms.ToolStripMenuItem($"PeakMeter v{Version}") { Enabled = false });
        _updateItem = new Forms.ToolStripMenuItem("", null, (_, _) => _ = Updater?.Install()) { Visible = false };
        _updateItem.Font = new Drawing.Font(_updateItem.Font, Drawing.FontStyle.Bold);
        menu.Items.Add(_updateItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.S("Anzeigen / Verstecken", "Show / hide") + "    " + Settings.HotkeyToggle, null, (_, _) => SetVisible(!_overlay!.IsVisible));
        _clickItem = new Forms.ToolStripMenuItem(L.S("Durchklicken", "Click-through") + "    " + Settings.HotkeyClickThrough, null, (_, _) => ToggleClickThrough()) { Checked = Settings.ClickThrough };
        menu.Items.Add(_clickItem);
        menu.Items.Add(L.S("Zurücksetzen", "Reset") + "    " + Settings.HotkeyReset, null, (_, _) => Meter.Reset());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.S("Einstellungen", "Settings"), null, (_, _) => ShowSettings());
        menu.Items.Add("Logs", null, (_, _) => ShowLogs());
        menu.Items.Add(L.S("Event-Timer", "Event timers"), null, (_, _) => ShowTimers());
        menu.Items.Add("Tickets", null, (_, _) => ShowTickets());
        menu.Items.Add(L.S("Odyle-Energie", "Odyle energy"), null, (_, _) => ShowEnergy());
        menu.Items.Add(L.S("Energie & Tickets lernen", "Learn energy & tickets"), null, (_, _) => ShowTicketProbe());
        menu.Items.Add(L.S("Server lernen (Raid)", "Learn servers (raid)"), null, (_, _) => ShowServerProbe());
        menu.Items.Add(L.S("Sammeln & Handwerk lernen", "Learn gathering & crafting"), null, (_, _) => ShowGatherProbe());
        menu.Items.Add(L.S("Gearscore & CP finden (Beta)", "Find gear score & CP (beta)"), null, (_, _) => ShowGearProbe());
        var party = new Forms.ToolStripMenuItem(L.S("Nur ich / meine Gruppe", "Only me / my party")) { Checked = Settings.PartyOnly, CheckOnClick = true };
        party.CheckedChanged += (_, _) => { Settings.PartyOnly = party.Checked; Settings.Save(); };
        menu.Items.Add(party);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.S("Demo-Kampf (Test)", "Demo fight (test)"), null, (_, _) => { SetVisible(true); Meter.StartDemo(); });
        menu.Items.Add(L.S("Einstellungsordner öffnen", "Open settings folder"), null, (_, _) =>
        {
            Directory.CreateDirectory(Settings.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", Settings.Dir) { UseShellExecute = true });
        });
        if (KofiUrl.Length > 0)
            menu.Items.Add(L.S("PeakMeter unterstützen ☕", "Support PeakMeter ☕"), null, (_, _) =>
                Process.Start(new ProcessStartInfo(KofiUrl) { UseShellExecute = true }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.S("Beenden", "Exit"), null, (_, _) => Shutdown());

        _tray = new Forms.NotifyIcon
        {
            Icon = TrayGlyph(),
            Text = $"PeakMeter v{Version} – Aion 2 DPS",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) SetVisible(!_overlay!.IsVisible); };
    }

    /// <summary>The PeakMeter logo at the notification area's size (sharp, not a scaled 32 px image).</summary>
    private static Drawing.Icon TrayGlyph()
    {
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res is not null)
                using (res.Stream)
                    return new Drawing.Icon(res.Stream, Forms.SystemInformation.SmallIconSize);
        }
        catch { }
        return Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? Drawing.SystemIcons.Application;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _overlay?.SavePlacement();
        Settings?.Save();
        _hotkeys?.Dispose();
        Updater?.Dispose();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        Meter?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>Capture → decoder → combat tracker, plus the name cache so players keep their names across restarts.</summary>
public sealed class Meter : IDisposable
{
    private readonly Settings _settings;
    private readonly NameCache _names = new(Path.Combine(Settings.Dir, "names-cache.json"));
    public HistoryStore History { get; } = new(Path.Combine(Settings.Dir, "fights"));
    public EventTimers Timers { get; } = new();
    public BossTimers Bosses { get; }
    public Odyle Odyle { get; }
    public Records Records { get; }
    public Characters Characters { get; } = new();

    /// <summary>The newest party roster (name, level, class, gear score, combat power); null outside a party.</summary>
    public PartyRosterEvent? Roster { get; private set; }

    /// <summary>Raised (on any thread) when the party's members change.</summary>
    public event Action? RosterChanged;

    /// <summary>Raised (on a worker thread) when the ranking server answered a kill with your place.</summary>
    public event Action<Ranking.Place, GameClass>? RankingPlaced;

    private readonly object _rosterGate = new();

    // Ready check answers: party members by character id, yourself apart. Cleared on a map load and with the party.
    private readonly Dictionary<ulong, bool> _ready = new();
    private bool? _selfReady;

    /// <summary>A member's ready check answer: true / false, or null when none was seen.</summary>
    public bool? ReadyOf(PartyMemberInfo m)
    {
        lock (_rosterGate)
        {
            if (Tracker.SelfName is { } self && string.Equals(m.Name, self, StringComparison.OrdinalIgnoreCase)) return _selfReady;
            return m.DbId != 0 && _ready.TryGetValue(m.DbId, out var r) ? r : null;
        }
    }

    private void ClearReady()
    {
        lock (_rosterGate)
        {
            if (_ready.Count == 0 && _selfReady is null) return;
            _ready.Clear();
            _selfReady = null;
        }
        RosterChanged?.Invoke();
    }
    private uint _ownPartyKey;   // your party's id, once a roster with you in it gave it
    private bool _selfInRoster;

    /// <summary>
    /// What a roster means for your party (as A2Tools-DPS-Meter handles it, GPL-3.0): the party finder also sends
    /// other parties' rosters (a whole roster without you, of another party: ignored); a partial one only updates
    /// the members it read; a whole one without you, or with you alone, means the party is over.
    /// </summary>
    private PartyRosterEvent? TakeRoster(PartyRosterEvent r)
    {
        var self = Tracker.SelfName;
        var hasSelf = self is not null && r.Members.Any(m => string.Equals(m.Name, self, StringComparison.OrdinalIgnoreCase));
        if (r.Complete && !hasSelf && _ownPartyKey != 0 && r.PartyKey != _ownPartyKey) return Roster;
        if (hasSelf)
        {
            _selfInRoster = true;
            if (r.PartyKey != 0) _ownPartyKey = r.PartyKey;
        }
        if (r.Complete && Roster is { Members.Count: >= 2 } && (r.Members.Count <= 1 || (_selfInRoster && self is not null && !hasSelf)))
        {
            _ownPartyKey = 0;
            _selfInRoster = false;
            return null;
        }
        if (r.Complete || Roster is null) return r.Members.Count > 0 ? r : null;
        // Partial: keep the members it did not read.
        var merged = Roster.Members.Where(m => !r.Members.Any(n => string.Equals(n.Name, m.Name, StringComparison.OrdinalIgnoreCase)))
            .Concat(r.Members).ToList();
        return r with { Members = merged };
    }

    private void SetRoster(PartyRosterEvent? roster)
    {
        var before = Roster;
        Roster = roster;
        Tracker.PartyNames = roster is null
            ? new HashSet<string>()
            : roster.Members.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The server repeats the roster every few seconds: only a real change counts.
        static string Key(PartyRosterEvent? x) => x is null ? "" :
            string.Join("|", x.Members.OrderBy(m => m.Name).Select(m => $"{m.Name}:{m.GearScore}:{m.CombatPower}:{m.Level}"));
        if (Key(before) != Key(Roster))
        {
            Log(roster is null ? "Party: left" : $"Party: {roster.Members.Count} members");
            RosterChanged?.Invoke();
        }
    }
    /// <summary>Raised on a worker thread after a fight was written to the logs.</summary>
    public event Action? FightSaved;

    /// <summary>The fight that just finished, for "share as link" from the meter.</summary>
    public FightRecord? LastFight { get; private set; }
    private readonly bool _demoOnly;
    private IEventSource? _capture;

    /// <summary>The game's ping in ms, measured from the captured traffic; null when not connected.</summary>
    public double? PingMs => (_capture as LiveCapture)?.Ping.Ms;
    private DemoFightSource? _demo;
    private int _savedVersion;
    private long _lastSave;

    private readonly bool _saveDemo;

    // Character switch: the login's energy waits here until the game names the character.
    private readonly object _loginGate = new();
    private (int Pool, int Bonus, long At)? _loginEnergy;
    private string? _identity;
    private long _identityAt;
    private long _liveEnergyAt = long.MinValue / 2;
    private bool _skewLogged;

    /// <summary>
    /// The game sent the energy for the character now logged in, since PeakMeter started (or since the switch to it).
    /// Until then the value shown is a stored one counted forward, and may be off.
    /// </summary>
    public bool EnergyConfirmed { get; private set; }

    /// <summary>Pets: what drops whose souls, and the player's collection.</summary>
    public PetBook PetBook { get; private set; } = null!;
    public PetCollection Pets { get; private set; } = null!;
    /// <summary>The last souls picked up (pet, amount), and when (Environment.TickCount64).</summary>
    public (IReadOnlyList<(int Pet, int Amount)> Souls, long At)? LastSouls { get; private set; }
    private (PetListEvent List, long At)? _petList;

    // Monsters that drop pet souls, as they come into view (entity → NPC code, when seen); cleared at a map load.
    private readonly Dictionary<uint, (int Code, long At)> _petMobs = new();

    /// <summary>Pet-soul monsters seen in range in the last few minutes and not killed since: NPC code → how many.</summary>
    public IReadOnlyDictionary<int, int> NearbyPetMonsters()
    {
        var now = Environment.TickCount64;
        lock (_petMobs)
        {
            foreach (var gone in _petMobs.Where(kv => now - kv.Value.At > 4 * 60_000).Select(kv => kv.Key).ToList()) _petMobs.Remove(gone);
            return _petMobs.Values.GroupBy(v => v.Code).ToDictionary(g => g.Key, g => g.Count());
        }
    }
    private long _selfSeenAt = long.MinValue / 2;

    private readonly OnlineCounter? _online;
    private BossShare? _bossShare;
    private CensusShare? _census;
    private LegionShare? _legions;

    public Meter(Settings settings, bool demo, bool saveDemo = false)
    {
        _saveDemo = saveDemo;
        _settings = settings;
        _demoOnly = demo;
        Data = GameData.Load(Path.Combine(AppContext.BaseDirectory, "data"), settings.Language);
        Tracker = new CombatTracker(Data, new MeterOptions { TargetMode = settings.BossOnly ? TargetMode.BossOnly : TargetMode.All });
        if (!demo && _names.Load() is { } cached) Tracker.ImportCache(cached);
        Tracker.EncounterFinished += OnFightFinished;
        Odyle = new Odyle(settings);
        if (!demo) _online = new OnlineCounter(settings, () => Status.State == CaptureState.Capturing);
        PetBook = PetBook.Load(Path.Combine(AppContext.BaseDirectory, "data"));
        Pets = new PetCollection(persistent: !demo);
        // The pet list at login is the server's whose character the game names next (or just named).
        Tracker.SelfIdentified += _ =>
        {
            var now = Environment.TickCount64;
            _selfSeenAt = now;
            if (_petList is { } pending && now - pending.At < 3 * 60_000)
            {
                _petList = null;
                Pets.SetList(Tracker.SelfServerId, pending.List.Levels, pending.List.Points);
                Log($"Pets: list of {pending.List.Levels.Count} levels / {pending.List.Points.Count} counts for server {Tracker.SelfServerId}");
            }
        };
        Tracker.Options.IdleTimeoutMs = Math.Clamp(settings.IdleTimeoutSec, 3, 120) * 1000;
        Timers.SetRegion(settings.Region);
        // The game says who is logged in (again every few minutes). A switch to another character brings that
        // character's energy back – unless the login already sent its exact energy, which then belongs to it.
        Tracker.SelfIdentified += name =>
        {
            var server = Tracker.SelfServerId;
            var now = Environment.TickCount64;
            lock (_loginGate)
            {
                var switched = !string.Equals(name, _identity, StringComparison.Ordinal);
                // The new character's energy may already be waiting (it often comes before the name): then it stays confirmed.
                if (switched && _identity is not null && _loginEnergy is null) EnergyConfirmed = false;
                _identity = name;
                _identityAt = now;
                if (_loginEnergy is { } le && now - le.At < 10 * 60_000)
                {
                    _loginEnergy = null;
                    Characters.Odyle(name, server, le.Pool, le.Bonus);
                    return;
                }
                if (!switched) return;
            }
            var stored = Characters.Get(name, server);
            if (stored is { OdylePool: >= 0, OdyleAt: { } at })
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Odyle.Restore(stored.OdylePool, stored.OdyleBonus, at));
            else
            {
                // Nothing known for this character: the value on screen belongs to someone else (the previous
                // character, or whoever was logged in when PeakMeter last ran). Only a value the game sent just
                // now, before the name, may stay.
                var fresh = now - Interlocked.Read(ref _liveEnergyAt) < 60_000;
                if (!fresh)
                {
                    Log($"Energy: no value known for {name} yet, hiding the previous one");
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Odyle.Clear());
                }
                else if (Odyle.Known)
                    Characters.Odyle(name, server, Odyle.Pool(DateTimeOffset.Now), Odyle.Bonus);
            }
        };
        Records = new Records(History, this);
        // Values entered before the bonus pool existed: anything above the cap was bonus energy.
        if (settings.OdyleValue > Odyle.Cap && settings.OdyleBonus == 0 && settings.OdyleFromGameAt is null)
            Odyle.Set(settings.OdyleValue);
        Tracker.RosterReceived += r =>
        {
            lock (_rosterGate) SetRoster(TakeRoster(r));
        };

        // World boss respawns: kills seen nearby and the in-game field boss list (map → exploration → field monsters).
        Bosses = new BossTimers(Path.Combine(Settings.Dir, "boss-timers.json"), Data, Path.Combine(AppContext.BaseDirectory, "data"), persistent: !demo);
        Bosses.SetCurrentServer(Tracker.SelfServerId);
        Tracker.BossNoticed += n => { if (!_demoOnly && !DemoRunning) Bosses.OnNotice(n); };
        Tracker.FieldBossListed += l =>
        {
            if (_demoOnly) return;
            Log($"Field boss list: map {l.MapId}, {l.Slots.Count}/{l.Count} slots");
            Bosses.OnList(l);
        };
        Tracker.SelfIdentified += _ => Bosses.SetCurrentServer(Tracker.SelfServerId);
        // Live world boss countdowns on the website: this server's timers, anonymously (follows "Count me anonymously").
        if (!demo) _bossShare = new BossShare(settings, Bosses, Data, Log, () => _demoOnly || DemoRunning);
        // The census on the website: class, server and combat power of the players seen, without names (same setting).
        if (!demo) _census = new CensusShare(settings, Data, Log);
        // Legions on the website: your own with the ranking, the players around you only with their own switch.
        if (!demo) _legions = new LegionShare(settings, Data, Log);
        Gathering = new Gathering(settings, Log);
        Gathering.LoadNames(Path.Combine(AppContext.BaseDirectory, "data"));
        _savedVersion = Tracker.CacheVersion;
    }

    public GameData Data { get; }

    /// <summary>Gathering counted from the game, per day and item.</summary>
    public Gathering Gathering { get; private set; } = null!;

    /// <summary>The settings, for windows that need them (share link, logs).</summary>
    public Settings Settings => _settings;
    public CombatTracker Tracker { get; }

    /// <summary>German boss name, or "Feldboss #slot" for a list slot whose boss is not known yet.</summary>
    public string BossName(int npcCode) => npcCode > 0 ? Data.NpcName(npcCode) : L.S($"Feldboss #{-npcCode % 100}", $"Field boss #{-npcCode % 100}");

    public CaptureStatus Status =>
        !LiveCapture.IsNpcapInstalled() ? new CaptureStatus(CaptureState.Error, "Npcap fehlt")
        : _capture?.Status ?? CaptureStatus.Stopped;

    public bool DemoRunning => _demo?.IsRunning == true;

    /// <summary>What the meter does with the game's events besides the fight tracker (energy, pets, counters).
    /// The demo feeds it too.</summary>
    private void OnGameEvent(GameEvent e)
    {
        if (e is ResourceRawEvent raw)
        {
            // Other counters in the same message (tickets, keys …): logged once each, to learn their layout.
            var hex = Convert.ToHexString(raw.Raw);
            if (_seenRaw.Add(hex)) Log($"Counter message (unknown): {hex} [char {Tracker.SelfName}]");
            return;
        }
        switch (e)
        {
            case PlayerLegionEvent pl when !_demoOnly && !DemoRunning:
                _legions?.Add(pl);
                return;
            case PartyLeftEvent:
                lock (_rosterGate)
                {
                    _ownPartyKey = 0;
                    _selfInRoster = false;
                    if (Roster is not null) SetRoster(null);
                }
                ClearReady();
                return;
            case ReadyCheckEvent rc:
                lock (_rosterGate)
                {
                    if (rc.IsSelf) _selfReady = rc.Ready;
                    else _ready[rc.DbId] = rc.Ready;
                }
                Log($"Ready check: {(rc.IsSelf ? "you" : "a member")} {(rc.Ready ? "ready" : "not ready")}");
                RosterChanged?.Invoke();
                return;
            case NpcSeenEvent ns when PetBook.ByNpc.ContainsKey(ns.NpcCode):
                lock (_petMobs) _petMobs[ns.ActorId] = (ns.NpcCode, Environment.TickCount64);
                break;
            case DeathEvent de:
                lock (_petMobs) _petMobs.Remove(de.ActorId);
                break;
            case ZoneChangedEvent { IsTeleport: false }:
                lock (_petMobs) _petMobs.Clear();
                ClearReady(); // into the dungeon (or anywhere else): the check is over
                break;
            case PetListEvent pl:
                if (Environment.TickCount64 - _selfSeenAt < 20_000 && Tracker.SelfServerId > 0)
                {
                    Pets.SetList(Tracker.SelfServerId, pl.Levels, pl.Points);
                    Log($"Pets: list of {pl.Levels.Count} levels / {pl.Points.Count} counts for server {Tracker.SelfServerId}");
                }
                else _petList = (pl, Environment.TickCount64);
                return;
            case PetSoulEvent ps:
                foreach (var (pet, amount) in ps.Souls) Pets.AddSouls(Tracker.SelfServerId, pet, amount);
                LastSouls = (ps.Souls, Environment.TickCount64);
                return;
            case ItemStackEvent st:
                Gathering.NoteStack(st.Item, st.Count, st.TimeMs, st.New);
                return;
            case CraftEvent ce:
                if (!_demoOnly && !DemoRunning) Gathering.AddCraft(ce.TimeMs);
                return;
            case CraftLevelEvent cl:
                if (!_demoOnly && !DemoRunning) Gathering.LevelUp(cl.Level);
                return;
            case GatherEvent ge:
                if (!_demoOnly && !DemoRunning) Gathering.Add(ge.Item, ge.TimeMs);
                return;
            case PetLevelEvent lv:
                Pets.SetLevel(Tracker.SelfServerId, lv.Pet, lv.Level);
                return;
        }
        if (e is not OdyleEnergyEvent o) return;
        Log($"Odyle from game: pool {o.Regen}, bonus {o.Bonus}, change {o.Change:+0;-0;0} ({Convert.ToHexString(o.Raw)})");
        try { File.AppendAllText(Path.Combine(Settings.Dir, "energy-events.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Tracker.SelfName}  pool {o.Regen}  bonus {o.Bonus}  change {(o.Change == OdyleEnergyEvent.ElsewhereChange ? $"in {o.Opcode:X4}" : o.Change.ToString())}  {Convert.ToHexString(o.Raw.AsSpan(0, Math.Min(o.Raw.Length, 64)))}{Environment.NewLine}"); } catch { }
        // Found in another message: only logged. The same bytes turn up in records that are not the logged-in
        // character's energy (a player saw "590 (+1)" and endless "energy full" toasts from v1.29.1 on).
        if (o.Change == OdyleEnergyEvent.ElsewhereChange) return;
        Interlocked.Exchange(ref _liveEnergyAt, Environment.TickCount64);
        EnergyConfirmed = true;
        // The value is always the logged-in character's: show it right away.
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Odyle.SetFromGame(o.Regen, o.Bonus));
        // Which character that is: at a login (Change 0) the name record can come before or after the energy,
        // and the previous character's name record also repeats now and then. So a login's energy always
        // waits for the next name record (it repeats every few minutes) instead of going to the previous one.
        if (o.Change == 0)
        {
            lock (_loginGate) _loginEnergy = (o.Regen, o.Bonus, Environment.TickCount64);
            return;
        }
        if (Tracker.SelfName is { } self) Characters.Odyle(self, Tracker.SelfServerId, o.Regen, o.Bonus);
    }

    public void Start()
    {
        if (_demoOnly || !LiveCapture.IsNpcapInstalled()) return;
        try
        {
            _capture = new LiveCapture(Data, new LiveCaptureOptions { DeviceName = _settings.CaptureDevice });
            _capture.EventDecoded += Tracker.Process;
            _capture.EventDecoded += OnGameEvent;
            _capture.StatusChanged += st =>
            {
                if (!_skewLogged && (_capture as LiveCapture)?.ClockSkewMs is { } skew)
                {
                    _skewLogged = true;
                    Log($"Capture clock is {skew / 1000.0:+0.0;-0.0} s off the PC clock: using the PC clock");
                }
                // The capture reports every couple of seconds; only a change of state is worth a line.
                var key = st.State + st.Message;
                if (key == _lastStatus) return;
                _lastStatus = key;
                Log($"Capture: {st.State} - {st.Message} (packets {st.Packets}, events {st.Events})");
            };
            _capture.Start();
        }
        catch (Exception ex)
        {
            _capture = null;
            Debug.WriteLine(ex);
        }
    }

    private static readonly object LogGate = new();
    private string? _lastStatus;

    /// <summary>A small text log in %AppData%\PeakMeter\peakmeter.log (capture state, saved fights) for bug reports.
    /// Kept under ~200 KB; no names or chat, only states and numbers.</summary>
    public static void Log(string line)
    {
        try
        {
            lock (LogGate)
            {
                var path = Path.Combine(Settings.Dir, "peakmeter.log");
                Directory.CreateDirectory(Settings.Dir);
                if (File.Exists(path) && new FileInfo(path).Length > 200_000) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ energy probe (finding Odyle in the traffic)

    private readonly object _probeGate = new();
    private StreamWriter? _probe;
    private long _probeUntil;
    private readonly Dictionary<ushort, int> _probeCounts = new();

    /// <summary>Frequent messages (combat, movement, heartbeats) carry no energy: left out of the probe.</summary>
    private static readonly HashSet<ushort> ProbeSkip =
    [
        AionMeter.Core.Protocol.Opcodes.Heartbeat, AionMeter.Core.Protocol.Opcodes.Cast, AionMeter.Core.Protocol.Opcodes.HitNotice,
        AionMeter.Core.Protocol.Opcodes.Damage, AionMeter.Core.Protocol.Opcodes.Dot, AionMeter.Core.Protocol.Opcodes.HpMp,
        AionMeter.Core.Protocol.Opcodes.RemainHp, AionMeter.Core.Protocol.Opcodes.Spawn, AionMeter.Core.Protocol.Opcodes.ObjectSpawn,
        AionMeter.Core.Protocol.Opcodes.ObjectGone,
    ];

    public bool ProbeRunning
    {
        get { lock (_probeGate) return _probe is not null; }
    }

    public TimeSpan ProbeLeft => TimeSpan.FromMilliseconds(Math.Max(0, _probeUntil - Environment.TickCount64));

    public string? ProbePath { get; private set; }

    /// <summary>
    /// Five minutes of the game's rarer messages (opcode + bytes) in %AppData%\PeakMeter\energy-probe-*.txt, with the
    /// energy values the player enters as markers in between. Only on this PC; used to find where the server sends
    /// Odyle energy. Returns false when no live capture is running.
    /// </summary>
    private bool _probeWide;

    /// <param name="wide">Also keep spawns, big packets and unpacked bundles (login state, other players' servers).</param>
    public bool StartProbe(string kind = "energy", bool wide = false)
    {
        if (_capture is not LiveCapture live) return false;
        lock (_probeGate)
        {
            if (_probe is not null) return true;
            Directory.CreateDirectory(Settings.Dir);
            ProbePath = Path.Combine(Settings.Dir, $"{kind}-probe-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            _probe = new StreamWriter(ProbePath);
            _probeCounts.Clear();
            _probeUntil = Environment.TickCount64 + 10 * 60_000;
            _probeWide = wide;
            _probe.WriteLine($"# PeakMeter {kind} probe {DateTime.Now:O}  (time_ms opcode length hex)");
        }
        live.Pipeline.Parser.Tap = ProbeTap;
        Log($"Probe started ({kind})");
        return true;
    }

    public void ProbeMark(string note)
    {
        lock (_probeGate)
        {
            _probe?.WriteLine($"# MARK {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {note}");
            _probe?.Flush();
        }
    }

    public void StopProbe()
    {
        if (_capture is LiveCapture live) live.Pipeline.Parser.Tap = null;
        lock (_probeGate)
        {
            if (_probe is null) return;
            _probe.WriteLine("# END");
            _probe.Dispose();
            _probe = null;
        }
        Log("Energy probe stopped");
    }

    private void ProbeTap(long timeMs, ushort opcode, ReadOnlySpan<byte> body)
    {
        if (_probeWide
                ? opcode is AionMeter.Core.Protocol.Opcodes.Heartbeat or AionMeter.Core.Protocol.Opcodes.Damage or AionMeter.Core.Protocol.Opcodes.Dot
                      or AionMeter.Core.Protocol.Opcodes.Cast or AionMeter.Core.Protocol.Opcodes.HitNotice or AionMeter.Core.Protocol.Opcodes.HpMp
                      or AionMeter.Core.Protocol.Opcodes.RemainHp || body.Length > 2_000_000
                : ProbeSkip.Contains(opcode) || body.Length > 32768) return;
        if (Environment.TickCount64 > _probeUntil)
        {
            ThreadPool.QueueUserWorkItem(_ => StopProbe());
            return;
        }
        lock (_probeGate)
        {
            if (_probe is null) return;
            // Anything sent hundreds of times in five minutes is movement or combat, not a resource counter.
            var n = _probeCounts[opcode] = _probeCounts.GetValueOrDefault(opcode) + 1;
            if (n > (_probeWide ? 4000 : 300)) return;
            _probe.Write(timeMs);
            _probe.Write(' ');
            _probe.Write(opcode.ToString("X4"));
            _probe.Write(' ');
            _probe.Write(body.Length);
            _probe.Write(' ');
            _probe.WriteLine(Convert.ToHexString(body));
        }
    }

    public void StartDemo()
    {
        _demo?.Dispose();
        Tracker.Reset();
        _demo = new DemoFightSource(e => { Tracker.Process(e); OnGameEvent(e); });
        _demo.Start(TimeSpan.FromSeconds(60));
    }

    public void SetBossOnly(bool bossOnly)
    {
        _settings.BossOnly = bossOnly;
        Tracker.Options.TargetMode = bossOnly ? TargetMode.BossOnly : TargetMode.All;
        _settings.Save();
    }

    /// <summary>Close the current fight and start counting fresh; known names stay known.</summary>
    public void Reset()
    {
        _demo?.Dispose();
        Tracker.Reset();
    }

    private readonly HashSet<string> _seenRaw = new();

    public void Tick()
    {
        Tracker.Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!_demoOnly && !DemoRunning && Tracker.SelfName is { } me) Characters.Seen(me, Tracker.SelfServerId, Tracker.SelfClass);
        if (_demoOnly || DemoRunning) return;
        var now = Environment.TickCount64;
        if (now - _lastSave < 10_000 || Tracker.CacheVersion == _savedVersion) return;
        _lastSave = now;
        _savedVersion = Tracker.CacheVersion;
        try { _names.Save(Tracker.ExportCache()); } catch { }
    }

    /// <summary>Boss fights always go to the logs, other fights when long enough. Demo fights never.</summary>
    private void OnFightFinished(FightRecord record)
    {
        var s = record.Summary;
        if (s.Combatants.Count > 0) LastFight = record;
        if (!_demoOnly && !DemoRunning && !_disposing) _census?.Add(record);
        if (((_demoOnly || DemoRunning) && !_saveDemo) || s.Combatants.Count == 0) return;
        if (s.Boss is null && s.CombatMs < _settings.LogMinSeconds * 1000L) return;
        if (_disposing) Save();
        else ThreadPool.QueueUserWorkItem(_ => Save());
        if (_settings.RankingOptIn && !_demoOnly && !DemoRunning && !_disposing)
        {
            var cls = s.Combatants.FirstOrDefault(c => c.IsSelf)?.Class ?? GameClass.Unknown;
            Ranking.Submit(record, Data, _settings.Region, Log, p => RankingPlaced?.Invoke(p, cls));
        }

        void Save()
        {
            try
            {
                History.Save(record);
                Log($"Fight saved: {s.Title}, {s.CombatMs / 1000}s, {s.PlayerCount} players, boss={s.Boss is not null}");
                FightSaved?.Invoke();
            }
            catch { }
        }
    }

    private bool _disposing;

    public void Dispose()
    {
        StopProbe();
        _disposing = true;
        _capture?.Dispose();
        _bossShare?.Dispose();
        _census?.Dispose();
        _legions?.Dispose();
        try { Gathering?.Upload(); } catch { }
        if (!_demoOnly) Tracker.Reset(); // closing mid-fight keeps the fight so far
        _demo?.Dispose();
        if (!_demoOnly) try { _names.Save(Tracker.ExportCache()); } catch { }
    }
}
