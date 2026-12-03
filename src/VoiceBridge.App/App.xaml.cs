using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VoiceBridge.Core;
using VoiceBridge.FishAudio;

namespace VoiceBridge.App;

public partial class App : Application
{
    private IHost? host;
    private SingleInstance? instance;
    private DispatcherTimer? handoffTimer;
    private bool waitingForHandoff;
    private const string AppUserModelId = "WeChatVoiceBridge";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(
        [MarshalAs(UnmanagedType.LPWStr)] string appId);

    protected override void OnStartup(StartupEventArgs e)
    {
        // The update helper runs from staging and the restarted build from the install
        // directory, so Windows would otherwise give each process its own taskbar button.
        // One explicit id groups all three windows under the same button.
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch (Exception) { /* Taskbar grouping is optional; never block startup. */ }
        base.OnStartup(e);
        // Before any window exists, so the first frame is already in the saved theme
        // (the update helper window included).
        Theme.Apply(Theme.ReadSaved());
        Theme.FollowWindows();
        // One smooth, frame-synced wheel scroll for every ScrollViewer in the app.
        SmoothScroll.Install();
        if (e.Args.Length > 0 && e.Args[0] == "--apply-update")
        {
            var installer = new UpdateInstallationWindow();
            MainWindow = installer;
            installer.Show();
            _ = installer.InstallAsync(e.Args);
            return;
        }
        instance = SingleInstance.TryEnter(() => Dispatcher.BeginInvoke(new Action(() =>
        {
            // While the installation window is still waiting for the user, a
            // second launch must not reveal the new main window either.
            if (waitingForHandoff) return;
            if (MainWindow is not { } window) return;
            window.Show(); window.WindowState = WindowState.Normal; window.Activate();
        })));
        if (instance is null) { Shutdown(); return; }
        var updateNotice = UpdateProcess.ReadRestartNotice(e.Args);
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatVoiceBridge");
        // Capture this before the main window initializes settings for a new installation.
        var existingUser = File.Exists(Path.Combine(dataDirectory, "settings.json"));
        // Apply the last successful refresh before any window can open the
        // picker; the fetch below only replaces it once the network answers.
        FishModelRefresh.Load();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false
        }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan });
        host = builder.Build();
        host.Start();
        var http = host.Services.GetRequiredService<HttpClient>();
        // Never block the first frame on the official docs; a failed refresh
        // leaves the cached or built-in catalog in place.
        _ = FishModelRefresh.RefreshIfStaleAsync(http, TimeSpan.FromHours(24));
        var window = new MainWindow(http, updateNotice);
        MainWindow = window;
        // Only runs once the main window is actually visible. During the 1.4.8
        // update handoff the window stays hidden, so no gate can reveal it. The
        // gate runs asynchronously: it waits for the update channel's verdict
        // before it decides what to promise, and a gate that took over owns the
        // dialog slot, so the release notes wait for the next launch.
        window.ContentRendered += ShowStartupDialogs;
        var handoff = UpdateHandoff.FromArguments(UpdateProcess.DirectoryPath, e.Args);
        if (handoff is null)
            MainWindow.Show();
        else
            AwaitInstallationConfirmation(handoff, e.Args);

        void ShowStartupDialogs(object? sender, EventArgs args)
        {
            window.ContentRendered -= ShowStartupDialogs;
            _ = RunStartupDialogsAsync(window);
        }

        async Task RunStartupDialogsAsync(MainWindow main)
        {
            if (await VersionGate.TryShowOnStartupAsync(main, main.ProbeUpdateForGateAsync)) return;
            ShowReleaseNotes();
        }

        void ShowReleaseNotes()
        {
            try
            {
                using var state = ReleaseNotesState.TryAcquire(dataDirectory);
                if (state?.ShouldShow(UpdateProcess.CurrentVersion, existingUser) != true)
                    return;
                var dialog = new ReleaseNotesDialog(UpdateProcess.CurrentVersion) { Owner = MainWindow };
                dialog.ShowDialog();
                state.Acknowledge(UpdateProcess.CurrentVersion);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The optional notice must not prevent the main application from opening.
            }
        }
    }

    /// <summary>
    /// The updated build has finished loading but must stay invisible until the user
    /// dismisses the installation window. Signalling readiness first keeps the
    /// installer's "did the new build start?" check (and its rollback on failure).
    /// </summary>
    private void AwaitInstallationConfirmation(UpdateHandoff handoff, string[] args)
    {
        waitingForHandoff = true;
        var previousShutdownMode = ShutdownMode;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try { handoff.SignalReady(); }
        catch (Exception)
        {
            // A broken handshake must never leave the app invisible.
            RestoreAndShow();
            return;
        }

        handoffTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        handoffTimer.Tick += (_, _) =>
        {
            // "go" is written when the user clicks 完成 or closes the helper window.
            // If the helper vanished without confirming (crash / force kill), showing
            // the new build is still the safe outcome.
            if (!handoff.ShouldShowMainWindow() && UpdateProcess.HelperStillRunning(args)) return;
            handoffTimer!.Stop();
            RestoreAndShow();
        };
        handoffTimer.Start();

        void RestoreAndShow()
        {
            waitingForHandoff = false;
            ShutdownMode = previousShutdownMode;
            try { handoff.Cleanup(); } catch (Exception) { }
            MainWindow?.Show();
            MainWindow?.Activate();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        host?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
