using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VoiceBridge.App;
using VoiceBridge.Audio;
using VoiceBridge.Core;
using Lambda = System.Linq.Expressions.Expression;

// DialogPreview [--theme Light|Dark/Default|Green|Pink|Blue] <output folder> [version ...]
// Off screen, with the app's own resources: the release notes for each version (default
// 1.6.0), then the reminder and privacy settings cards of a sample contact. Prints what it
// measured and saves PNGs at 2x. Preview sounds play at volume 0, so nothing is audible.
// The theme defaults to the app's own default, 浅色 + 默认.
var appearance = new AppearanceSettings();
if (Array.IndexOf(args, "--theme") is var themeAt and >= 0 && themeAt + 1 < args.Length)
{
    var parts = args[themeAt + 1].Split('/');
    appearance = new AppearanceSettings
    {
        Mode = Enum.Parse<ThemeMode>(parts[0], true),
        Tint = parts.Length > 1 ? Enum.Parse<ThemeTint>(parts[1], true) : ThemeTint.Default
    };
    args = [.. args[..themeAt], .. args[(themeAt + 2)..]];
}
var realClick = args.Length > 0 && args[0] == "--realclick";
if (realClick) args = args[1..];
// --gate renders the version gate in each decision case; it never clicks the
// update button, so no network or user data is touched.
var gate = args.Length > 0 && args[0] == "--gate";
if (gate) args = args[1..];
// --app-settings renders the real MainWindow Settings -> 语音服务 section across themes.
var appSettings = args.Length > 0 && args[0] == "--app-settings";
if (appSettings) args = args[1..];
// --app-home measures and renders the Home page across contact counts & message volumes.
var appHome = args.Length > 0 && args[0] == "--app-home";
if (appHome) args = args[1..];
// --mimo-voices saves and reloads MiMo entries in memory using the real editors.
var mimoVoices = args.Length > 0 && args[0] == "--mimo-voices";
if (mimoVoices) args = args[1..];
var output = Path.GetFullPath(args.Length > 0 ? args[0] : "dialog-preview");
var versions = args.Length > 1 ? args[1..] : ["1.6.0"];
Directory.CreateDirectory(output);
var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok) failures++;
}

var thread = new Thread(() =>
{
    // As in the app, code awaiting in a handler continues on this thread.
    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
    // A plain Application with App.xaml's resources. Never construct App itself: its
    // constructor queues OnStartup, which would knock on a running copy of the app.
    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, Resources = AppResources() };
    // As App.OnStartup does: the colors come from the theme, not from App.xaml.
    typeof(ReleaseNotesDialog).Assembly.GetType("VoiceBridge.App.Theme", true)!
        .GetMethod("Apply", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [appearance]);
    Console.WriteLine($"[theme] {appearance.Mode} / {appearance.Tint}");
    var owner = new Window
    {
        Width = 1000, Height = 760, Left = -9000, Top = -3000, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual, WindowStyle = WindowStyle.None
    };
    owner.Show();

    try
    {
        if (realClick)
        {
            // A real mouse click on 完成, which a raised Click event cannot reproduce. The card is
            // moved so 完成 sits under the pointer where it already is; the pointer never moves,
            // and nothing is clicked unless this window is the one under it.
            // As in the app: a real click on a ⋮ button whose Click handler opens the card with ShowDialog.
            var launcher = new Window
            {
                Width = 140, Height = 80, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Background = Brushes.White
            };
            var more = new Button { Content = "⋮", Width = 60, Height = 40 };
            launcher.Content = more;
            more.Click += (_, _) => Settings(launcher, ("自定义暗语", "two clicks"));
            launcher.Show();
            Pump(300);
            var spot = PresentationSource.FromVisual(launcher)!.CompositionTarget!.TransformFromDevice.Transform(RealMouse.Position());
            launcher.Left = spot.X - 70;
            launcher.Top = spot.Y - 40;
            Pump(300);
            if (RealMouse.Over(new System.Windows.Interop.WindowInteropHelper(launcher).Handle))
            {
                RealMouse.Down(); Pump(90); RealMouse.Up(); Pump(200);
            }
            else Console.WriteLine("[real] launcher: skipped, the pointer is not over it");
            launcher.Close();
        }
        else
        {
            if (appSettings) RenderAppSettings();
            else if (appHome) RenderAppHome();
            else if (mimoVoices) PreviewMiMoVoices(owner);
            else if (gate) Gates(owner);
            else
            {
                foreach (var version in versions) Centring(version);
                foreach (var version in versions) ReleaseNotes(owner, version);
                Settings(owner);
                Guide();
            }
        }
    }
    finally
    {
        owner.Close();
        app.Shutdown();
    }
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

void PreviewMiMoVoices(Window owner)
{
    void Click(ProfileEditor editor, string caption)
    {
        var button = Descendants(editor).OfType<Button>().Single(item => Equals(item.Content, caption));
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        editor.UpdateLayout();
    }

    void SaveDialog(ProfileEditor editor, Action edit)
    {
        editor.Owner = owner;
        editor.ShowActivated = false;
        editor.Opacity = 0;
        editor.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            try { edit(); }
            catch (Exception error) { Check(false, $"[MiMo] {editor.Title} failed: {error.Message}"); }
            finally { if (editor.IsVisible) editor.Close(); }
        }));
        Check(editor.ShowDialog() == true, $"[MiMo] saved {editor.Title}");
    }

    var serviceEditor = new ProviderEditor(null);
    SaveDialog(serviceEditor, () =>
    {
        var list = Descendants(serviceEditor).OfType<ListBox>().Single();
        list.SelectedItem = list.Items.OfType<PresetChoice>().Single(item => item.Preset.Id == ServiceIdentity.MiMo);
        Click(serviceEditor, "下一步");
        Descendants(serviceEditor).OfType<PasswordBox>().Single().Password = "mimo-test-key";
        Click(serviceEditor, "保存");
    });
    var provider = serviceEditor.Result;
    Check(provider.Kind == SpeechProviderKind.MiMo && provider.Model == SpeechModels.MiMoTts &&
          SpeechModels.Listed(provider).Contains(SpeechModels.MiMoVoiceClone), "[MiMo] both models available after adding the service");

    var presetEditor = new VoiceEditor(null, [provider]);
    SaveDialog(presetEditor, () =>
    {
        Click(presetEditor, "下一步");
        var presets = Descendants(presetEditor).OfType<ComboBox>().Single(box => box.Items.OfType<CatalogVoice>().Any());
        Check(Equals(presets.SelectedValue, "mimo_default"), "[MiMo] default preset selected");
        presets.SelectedValue = "冰糖";
        Click(presetEditor, "保存");
    });
    Check(presetEditor.Result.VoiceId == "冰糖" && presetEditor.Result.Model == SpeechModels.MiMoTts,
        "[MiMo] preset id and matching model stored");

    var reference = Path.Combine(Path.GetTempPath(), "fake-mimo-reference.wav");
    var cloneEditor = new VoiceEditor(null, [provider]);
    SaveDialog(cloneEditor, () =>
    {
        Click(cloneEditor, "下一步");
        var models = Descendants(cloneEditor).OfType<ComboBox>().Single(box => box.Items.OfType<ModelChoice>().Any());
        models.SelectedValue = SpeechModels.MiMoVoiceClone;
        cloneEditor.UpdateLayout();
        var controls = Descendants(cloneEditor).OfType<FrameworkElement>().Where(item => item.IsVisible).ToArray();
        Check(controls.OfType<Button>().Any(button => Equals(button.Content, "选择文件")) &&
              !controls.OfType<ComboBox>().Any(box => box.Items.OfType<CatalogVoice>().Any()),
            "[MiMo] selecting clone shows the file picker in place of presets");
        Check(controls.OfType<TextBlock>().Any(block => block.Text.Contains("每次合成都将参考录音发送")),
            "[MiMo] clone shows the cloud upload notice");
        var inputs = controls.OfType<TextBox>().ToArray();
        inputs.Single(box => !box.IsReadOnly).Text = "测试克隆音色";
        // Simulate the path returned by the native file dialog.
        inputs.Single(box => box.IsReadOnly).Text = reference;
        Click(cloneEditor, "保存");
    });
    var clone = cloneEditor.Result;
    Check(clone.Model == SpeechModels.MiMoVoiceClone && clone.VoiceId == "" && clone.ReferenceAudioPath == reference,
        "[MiMo] clone stored with its pinned model and local path");

    var settings = new LocalSettings { Providers = [provider], VoiceLibrary = [presetEditor.Result, clone] };
    var json = JsonSerializer.Serialize(settings);
    var restored = JsonSerializer.Deserialize<LocalSettings>(json)!;
    Check(restored.VoiceLibrary[1] == clone && !json.Contains("mimo-test-key", StringComparison.Ordinal),
        "[MiMo] settings round-trip preserves the clone and excludes the credential");
    var main = new MainWindow(restored) { ShowActivated = false, Opacity = 0 };
    main.Show();
    try
    {
        main.TestVoiceBox.SelectedValue = clone.Id;
        Check(Equals(main.TestVoiceBox.SelectedValue, clone.Id), "[MiMo] restored clone is selectable for preview");
    }
    finally { main.Close(); }
}

// The 使用说明 page at the main window's content width (660 DIP) on the page background.
void Guide()
{
    // No window: a window is capped at the screen's height, and the part beyond it draws badly.
    var page = new Border
    {
        Width = 660 + 68, Padding = new Thickness(34, 24, 34, 24),
        Background = (Brush)Application.Current.Resources["PageBg"], Child = new UserGuide()
    };
    TextOptions.SetTextFormattingMode(page, TextFormattingMode.Display);
    void Layout()
    {
        page.Measure(new Size(page.Width, double.PositiveInfinity));
        page.Arrange(new Rect(new Size(page.Width, page.DesiredSize.Height)));
        page.UpdateLayout();
    }
    Layout();
    // The page opens the newest release itself once loaded; there is no Loaded without a window.
    if (Descendants(page).OfType<Expander>().FirstOrDefault() is { } newest) newest.IsExpanded = true;
    Layout();
    var expanders = Descendants(page).OfType<Expander>().ToArray();
    var more = Descendants(page).OfType<Button>().FirstOrDefault(button => (button.Content as string)?.StartsWith("查看更早") == true);
    Console.WriteLine($"[guide] {page.ActualHeight:0} DIP tall; {expanders.Length} release rows shown; “{more?.Content}”");
    var chips = Descendants(page).OfType<ItemsControl>().Where(list => list.Name.EndsWith("Vendors")).Sum(list => list.Items.Count);
    Check(chips == ProviderCatalog.All.Count, $"[guide] every service in the catalogue has a chip ({chips} of {ProviderCatalog.All.Count})");
    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(page.ActualWidth * 2), (int)Math.Ceiling(page.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
    bitmap.Render(page);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using (var stream = File.Create(Path.Combine(output, "guide.png"))) encoder.Save(stream);
    Console.WriteLine($"saved guide.png ({bitmap.PixelWidth}x{bitmap.PixelHeight})");
}

// Off screen, WPF pulls the dialog onto the nearest monitor, which hides where it would
// centre. So this check uses an owner in the middle of the work area, with both windows
// fully transparent, click-through and never activated, for well under a second.
void Centring(string version)
{
    var area = SystemParameters.WorkArea;
    var host = new Window
    {
        Width = 1000, Height = 760, Left = area.Left + (area.Width - 1000) / 2, Top = area.Top + (area.Height - 760) / 2,
        WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0, Background = Brushes.Transparent,
        ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual
    };
    host.Show();
    var dialog = new ReleaseNotesDialog(version) { Owner = host, ShowActivated = false, Opacity = 0 };
    var events = new List<string>();
    dialog.SizeChanged += (_, e) => events.Add($"height {e.NewSize.Height:0.##}");
    dialog.LocationChanged += (_, _) => events.Add($"top {dialog.Top:0.##}");
    dialog.Show();
    Pump(300);
    var centre = host.Top + host.ActualHeight / 2 - dialog.ActualHeight / 2;
    Console.WriteLine($"[{version}] on screen: " + string.Join(" → ", events));
    Check(Math.Abs(dialog.Top - centre) < 1, $"[{version}] centred on its owner (top {dialog.Top:0.##}, centre {centre:0.##})");
    dialog.Close();
    host.Close();
    Pump(100);
}

void ReleaseNotes(Window owner, string version)
{
    var dialog = new ReleaseNotesDialog(version) { Owner = owner };
    var scroller = (ScrollViewer)dialog.FindName("NotesScroller");
    var content = (StackPanel)dialog.FindName("NotesContent");
    dialog.Show();
    Pump(400);
    var bar = (ScrollBar)scroller.Template.FindName("PART_VerticalScrollBar", scroller);
    var tag = "notes-" + version;
    Console.WriteLine($"[{version}] laid out at {VisualTreeHelper.GetDpi(dialog).PixelsPerDip:0.##}x DPI");
    Console.WriteLine($"[{version}] box {scroller.ActualHeight:0.##} (max {scroller.MaxHeight:0.##}), " +
        $"content {scroller.ExtentHeight:0.##}, scrollable {scroller.ScrollableHeight:0.##}");
    Save(dialog, Path.Combine(output, tag + "-1-opened.png"));
    var view = (FrameworkElement)scroller.Template.FindName("PART_ScrollContentPresenter", scroller);
    // Alpha of the text mask at its first and last stop: 1 = drawn, 0 = faded out.
    (double First, double Last)? Mask() => view.OpacityMask is LinearGradientBrush { GradientStops: { Count: > 1 } stops }
        ? (stops[0].Color.A / 255.0, stops[^1].Color.A / 255.0) : null;
    if (scroller.ScrollableHeight <= 0)
    {
        Check(double.IsNaN(scroller.Height), $"[{version}] notes fit: natural height, no cut");
        Check(Mask() is null, $"[{version}] notes fit: no fade at either edge");
        dialog.Close();
        return;
    }
    Check(Mask() is (1, 0), $"[{version}] opened: the bottom fades out, the top does not ({Mask()})");

    // Where the bottom edge cuts: as a fraction of the line it falls in.
    var cut = scroller.ActualHeight;
    var hit = Lines(content).FirstOrDefault(line => line.Top <= cut && cut < line.Top + line.Height);
    if (hit.Block is null) Check(false, $"[{version}] bottom edge cuts a line");
    else
    {
        var fraction = (cut - hit.Top) / hit.Height;
        var words = hit.Block.Text.Length > 14 ? hit.Block.Text[..14] + "…" : hit.Block.Text;
        Console.WriteLine($"[{version}] cut in line {hit.Index + 1} of “{words}” at {fraction:P0} of {hit.Height:0.##}");
        Check(Math.Abs(fraction - 0.5) < 0.05, $"[{version}] bottom edge shows exactly half a line");
    }
    Check(bar.Opacity < 0.01, $"[{version}] scrollbar hidden before scrolling (opacity {bar.Opacity:0.##})");

    // Stay inside the middle of the scroll range, however long the notes are: the frame-by-frame
    // part below must end with text both above and below the box.
    var start = Math.Min(90, scroller.ScrollableHeight * 0.4);
    var stride = Math.Min(6, scroller.ScrollableHeight * 0.4 / 12);
    scroller.ScrollToVerticalOffset(start);
    Pump(200);
    Check(bar.Opacity > 0.99, $"[{version}] scrollbar shown while scrolling (opacity {bar.Opacity:0.##})");
    Save(dialog, Path.Combine(output, tag + "-2-scrolling.png"));
    Pump(1500);
    Check(bar.Opacity < 0.01, $"[{version}] scrollbar gone 1.5 s after scrolling stops (opacity {bar.Opacity:0.##})");
    Save(dialog, Path.Combine(output, tag + "-3-idle.png"));
    // The app's smooth wheel scrolling moves the notes a little on every frame.
    for (var step = 1; step <= 12; step++)
    {
        scroller.ScrollToVerticalOffset(start + step * stride);
        Pump(16);
    }
    Check(bar.Opacity > 0.99, $"[{version}] scrollbar fully shown while scrolling frame by frame (opacity {bar.Opacity:0.##})");
    Check(Mask() is (0, 0), $"[{version}] mid-way: both edges fade ({Mask()})");
    scroller.ScrollToEnd();
    Pump(1500);
    Check(Mask() is (0, 1), $"[{version}] at the end: only the top fades ({Mask()})");
    Save(dialog, Path.Combine(output, tag + "-4-end.png"));
    dialog.Close();
    Pump(100);
}

void Settings(Window owner, (string Choice, string Text)? probe = null)
{
    var assembly = typeof(ReleaseNotesDialog).Assembly;
    var cardType = assembly.GetType("VoiceBridge.App.ContactCard", true)!;
    var voiceType = assembly.GetType("VoiceBridge.App.VoiceChoice", true)!;
    var dialogType = assembly.GetType("VoiceBridge.App.ModeSettingsDialog", true)!;
    var voices = Activator.CreateInstance(typeof(ObservableCollection<>).MakeGenericType(voiceType))!;
    // ContactCard is internal: build its callbacks for the card type found by reflection.
    var choose = Lambda.Lambda(typeof(Func<,,>).MakeGenericType(cardType, typeof(string), typeof(bool)),
        Lambda.Constant(true), Lambda.Parameter(cardType), Lambda.Parameter(typeof(string))).Compile();
    var changed = Lambda.Lambda(typeof(Action<>).MakeGenericType(cardType),
        Lambda.Empty(), Lambda.Parameter(cardType)).Compile();
    var profile = new ContactProfile
    {
        AccountId = "preview", ConversationId = "wxid_preview", Name = "小林", Selected = true,
        Reminder = new ReminderSettings { Enabled = true }
    };
    var card = Activator.CreateInstance(cardType, profile, voices, choose, changed)!;
    string Read(string property) => (string)cardType.GetProperty(property)!.GetValue(card)!;

    var clock = Stopwatch.StartNew();
    var cancelledAt = 0L;
    var log = new List<string>();
    async Task Preview(string sound, CancellationToken token)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", sound + ".wav");
        var started = clock.ElapsedMilliseconds;
        try
        {
            await new WindowsPlayer("", 0f).PlayAsync(new AudioData(File.ReadAllBytes(path), IsWave: true),
                start => { start(); return true; }, token);
            log.Add($"finished after {clock.ElapsedMilliseconds - started} ms");
        }
        catch (OperationCanceledException)
        {
            log.Add($"stopped {clock.ElapsedMilliseconds - cancelledAt} ms after cancel");
            throw;
        }
    }
    Func<string, CancellationToken, Task> preview = Preview;
    Window Open(ModeKind kind)
    {
        var window = (Window)Activator.CreateInstance(dialogType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { card, kind, preview }, null)!;
        window.Owner = owner;
        window.Show();
        Pump(400);
        return window;
    }

    if (probe is { } wanted)
    {
        var card2 = (Window)Activator.CreateInstance(dialogType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { card, ModeKind.Privacy, preview }, null)!;
        card2.Topmost = true;
        card2.Owner = owner;
        card2.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        // Modal, as the app opens it: the probe runs inside ShowDialog's loop.
        var outcome = "not run";
        card2.Dispatcher.BeginInvoke(new Action(() => outcome = RunProbe()), DispatcherPriority.ApplicationIdle);
        try { card2.ShowDialog(); }
        catch (Exception error) { outcome += $"; ShowDialog threw {error.GetType().Name}: {error.Message}"; }
        Console.WriteLine(outcome);
        Pump(200);
        return;

        string RunProbe()
        {
        Pump(400);
        var mine = new System.Windows.Interop.WindowInteropHelper(card2).Handle;
        var fromDevice = PresentationSource.FromVisual(card2)!.CompositionTarget!.TransformFromDevice;
        // Slide the card so the given element's centre is under the (unmoved) pointer.
        bool Under(FrameworkElement target)
        {
            var pointer = fromDevice.Transform(RealMouse.Position());
            var offset = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), card2);
            card2.Left = pointer.X - offset.X;
            card2.Top = pointer.Y - offset.Y;
            Pump(300);
            return RealMouse.Over(mine);
        }
        var row = Named<Border>(card2, wanted.Choice);
        if (wanted.Text == "two clicks")
        {
            // As a person does it: a real click on the row first (activates the card,
            // focuses the empty box and the IME), then a real click on 完成.
            if (!Under(row)) { card2.Close(); return "[real] two clicks: skipped, the pointer is not over the card"; }
            RealMouse.Down(); Pump(90); RealMouse.Up(); Pump(800);
            wanted = (wanted.Choice, "");
            // Then a real click into the empty box, where a person would type, with the input
            // method switched to Chinese the way a Chinese user's usually is.
            var field = Descendants(card2).OfType<TextBox>().First();
            if (Under(field)) { RealMouse.Down(); Pump(90); RealMouse.Up(); }
            Pump(300);
            System.Windows.Input.InputMethod.Current.ImeState = System.Windows.Input.InputMethodState.On;
            System.Windows.Input.InputMethod.Current.ImeConversionMode = System.Windows.Input.ImeConversionModeValues.Native;
            Pump(600);
            Console.WriteLine($"[ime] state {System.Windows.Input.InputMethod.Current.ImeState}, mode {System.Windows.Input.InputMethod.Current.ImeConversionMode}");
            // The app's card is not topmost: an input method window may sit above it.
            card2.Topmost = false;
            var finishSpot = Descendants(card2).OfType<Button>().First(button => button.Content as string == "完成");
            var topLeft = finishSpot.PointToScreen(new Point());
            var bottomRight = finishSpot.PointToScreen(new Point(finishSpot.ActualWidth, finishSpot.ActualHeight));
            var box = Descendants(card2).OfType<TextBox>().First();
            var boxTop = box.PointToScreen(new Point());
            for (var wait = 0; wait < 6; wait++)
            {
                Pump(500);
                var screen = finishSpot.PointToScreen(new Point(finishSpot.ActualWidth / 2, finishSpot.ActualHeight / 2));
                Console.WriteLine($"[real] {500 * (wait + 1)} ms after the row click, the window at 完成 is: {RealMouse.Describe(screen)}");
            }
            Console.WriteLine($"[real] 完成 spans {topLeft.X:0},{topLeft.Y:0} – {bottomRight.X:0},{bottomRight.Y:0}; the box starts at {boxTop.X:0},{boxTop.Y:0}");
            foreach (var line in RealMouse.InputMethodWindows()) Console.WriteLine("[ime] " + line);
        }
        else
        {
            row.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Pump(300);
            if (wanted.Text.Length > 0) Descendants(card2).OfType<TextBox>().First().Text = wanted.Text;
            Pump(500);
        }
        var finish = Descendants(card2).OfType<Button>().First(button => button.Content as string == "完成");
        Under(finish);
        var shut = false;
        card2.Closed += (_, _) => shut = true;
        var focus = System.Windows.Input.Keyboard.FocusedElement?.GetType().Name;
        string said;
        if (!RealMouse.Over(mine)) said = $"[real] {wanted.Choice}/“{wanted.Text}”: skipped, the pointer is not over the card";
        else
        {
            // Like a person: the window handles the press (focus moves, layout settles) before the release.
            RealMouse.Down();
            Pump(90);
            RealMouse.Up();
            Pump(500);
            said = $"[real modal] {wanted.Choice}/“{wanted.Text}” (focus {focus}): 完成 {(shut ? "closed the card" : "did NOT close the card")}";
        }
        if (!shut) card2.Close();
        return said;
        }
    }

    Console.WriteLine($"[cards] privacy summary “{Read("PrivacySummary")}”, reminder summary “{Read("ReminderSummary")}”");
    var reminder = Open(ModeKind.Reminder);
    Save(reminder, Path.Combine(output, "settings-1-reminder.png"));
    var sounds = Named<ComboBox>(reminder, "提醒音");
    var words = Named<ComboBox>(reminder, "提醒词");
    var play = Named<Button>(reminder, "试听提醒音");
    Console.WriteLine("[sounds] " + string.Join(" | ", sounds.Items.Cast<object>().Select(Label)));
    Check(Label(sounds.SelectedItem!) == "闹钟 1", $"[sounds] closed box shows the sound in use ({Label(sounds.SelectedItem!)})");
    Check(Label(sounds.Items[^1]!) == "选择本机音频", "[sounds] last item is the 选择本机音频 action");
    Menu(sounds, Path.Combine(output, "settings-2-sound-menu.png"));
    Console.WriteLine("[wording] " + string.Join(" | ", words.Items.Cast<object>().Select(Label)));
    Menu(words, Path.Combine(output, "settings-3-wording-menu.png"));

    Click(play);
    Pump(300);
    Check(Text(play) == "取消" && AutomationProperties.GetName(play) == "取消试听", $"[preview] button reads 取消 while playing ({Text(play)})");
    Save(reminder, Path.Combine(output, "settings-4-previewing.png"));
    cancelledAt = clock.ElapsedMilliseconds;
    Click(play);
    Pump(400);
    Check(Text(play) == "试听", $"[preview] 取消 stops it and the button reads 试听 again ({Text(play)})");
    Console.WriteLine("[preview] " + string.Join("; ", log));
    Check(log.Count == 1 && log[0].StartsWith("stopped"), "[preview] playback was stopped, not left running");

    log.Clear();
    Click(play);
    Pump(300);
    cancelledAt = clock.ElapsedMilliseconds;
    reminder.Close();
    Pump(400);
    Console.WriteLine("[preview] after closing the card: " + string.Join("; ", log));
    Check(log.Count == 1 && log[0].StartsWith("stopped"), "[preview] closing the card stops the sound");

    var privacy = Open(ModeKind.Privacy);
    Save(privacy, Path.Combine(output, "settings-5-privacy.png"));
    Named<CheckBox>(privacy, "开启隐私模式").IsChecked = true;
    Pump(200);
    privacy.Close();

    // 自定义暗语 picked but left empty: 完成 must still close the card.
    var secretCard = Open(ModeKind.Privacy);
    var secretRow = Named<Border>(secretCard, "自定义暗语");
    secretRow.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
        System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
    Pump(400);
    var focusAfterChoice = System.Windows.Input.Keyboard.FocusedElement?.GetType().Name ?? "nothing";
    var done = Descendants(secretCard).OfType<Button>().First(button => button.Content as string == "完成");
    var middle = done.TranslatePoint(new Point(done.ActualWidth / 2, done.ActualHeight / 2), secretCard);
    var hit = secretCard.InputHitTest(middle) as DependencyObject;
    var hitsDone = hit is not null && (hit == done || done.IsAncestorOf(hit));
    Console.WriteLine($"[secret] style {Read("PrivacySummary")}; 完成 enabled {done.IsEnabled}, visible {done.IsVisible}, " +
        $"hit at its centre: {hit?.GetType().Name ?? "nothing"} (inside 完成: {hitsDone}); focus {System.Windows.Input.Keyboard.FocusedElement?.GetType().Name}");
    Save(secretCard, Path.Combine(output, "settings-7-secret-empty.png"));
    var closed = false;
    secretCard.Closed += (_, _) => closed = true;
    Click(done);
    Pump(300);
    Check(hitsDone, "[secret] nothing covers 完成 when 自定义暗语 is empty");
    Check(closed, "[secret] 完成 closes the card when 自定义暗语 is empty");
    if (!closed) secretCard.Close();
    var style = ((PrivacySettings)cardType.GetProperty("Privacy")!.GetValue(card)!).Style;
    Check(style == PrivacyStyle.WeChat, $"[secret] an empty 自定义暗语 is kept as 只报来消息 ({style})");
    Check(focusAfterChoice != "TextBox", $"[secret] picking 自定义暗语 does not focus the box ({focusAfterChoice})");
    Console.WriteLine($"[cards] privacy summary “{Read("PrivacySummary")}”");
    var again = Open(ModeKind.Reminder);
    var choices = Named<ComboBox>(again, "提醒词").Items.Cast<object>().Select(Label).ToArray();
    Console.WriteLine("[wording] with privacy on: " + string.Join(" | ", choices));
    Check(!choices.Contains("复述消息内容"), "[wording] privacy on: no 复述消息内容");
    Save(again, Path.Combine(output, "settings-6-reminder-privacy-on.png"));
    again.Close();
}

// The version gate in every decision case: which paragraph it leads with, which
// buttons it shows, and whether the support band comes from WeChatSession.
void Gates(Window owner)
{
    var type = typeof(ReleaseNotesDialog).Assembly.GetType("VoiceBridge.App.VersionGateDialog", true)!;
    var min = VoiceBridge.WeChat.WeChatSession.MinSupportedVersion;
    var max = VoiceBridge.WeChat.WeChatSession.MaxSupportedVersion;
    var cases = new (string Name, string Raw, string? Published, string? Support)[]
    {
        ("newer-bridge-covers", "4.2.0.60", "1.8.4", "4.1.11-4.2.0.60"),
        ("newer-bridge-not-yet", "4.2.0.60", "1.8.4", "4.1.11-4.2.0.53"),
        ("latest-too-new", "4.2.0.60", null, null),
        ("too-old", "4.1.10.99", null, null),
        ("unreadable", "4.2.0.beta", null, null)
    };
    foreach (var item in cases)
    {
        Version.TryParse(item.Raw, out var parsed);
        var decision = VersionGatePolicy.Decide(item.Raw, parsed, min, max, item.Support, "1.8.3", item.Published);
        var dialog = (Window)Activator.CreateInstance(type,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new object?[] { decision, null }, null)!;
        dialog.Owner = owner;
        dialog.Show();
        Pump(400);
        var buttons = Descendants(dialog).OfType<Button>().Select(button => button.Content as string)
            .Where(text => !string.IsNullOrEmpty(text)).ToArray();
        var lines = Descendants(dialog).OfType<TextBlock>().Select(block => block.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        Console.WriteLine($"[gate {item.Name}] buttons: {string.Join(" | ", buttons)}");
        Console.WriteLine($"[gate {item.Name}] text: {string.Join(" ¶ ", lines)}");
        Check(buttons.Length == (decision.OffersWeChatUpdate ? 3 : 2),
            $"[gate {item.Name}] {(decision.OffersWeChatUpdate ? "three" : "two")} buttons");
        Check(buttons.Contains("退出应用") && buttons.Any(text => text!.StartsWith("更新语音桥")),
            $"[gate {item.Name}] 退出应用 and 更新语音桥 are both present");
        Check(!decision.OffersWeChatUpdate || buttons.Contains("更新微信"),
            $"[gate {item.Name}] 更新微信 only for a client below the lower bound");
        Save(dialog, Path.Combine(output, "gate-" + item.Name + ".png"));
        dialog.Close();
        Pump(100);
    }
}

void RenderAppSettings()
{
    var demo = new LocalSettings
    {
        SetupCompleted = true,
        WeChatRoot = @"C:\Demo\xwechat_files",
        WeChatAccount = "wxid_demo",
        Providers =
        [
            new SpeechProviderProfile { Id = "p1", Kind = SpeechProviderKind.Fish, Preset = "fish", Name = "主力密钥", Vendor = "fish", Endpoint = "https://api.fish.audio", Enabled = true, CredentialId = "k1", AvailableModels = ["s2-pro"] },
            new SpeechProviderProfile { Id = "p2", Kind = SpeechProviderKind.Fish, Preset = "fish", Name = "备用密钥", Vendor = "fish", Endpoint = "https://api.fish.audio", Enabled = false, CredentialId = "k2", AvailableModels = ["s2-pro"] },
            new SpeechProviderProfile { Id = "p3", Kind = SpeechProviderKind.OpenAiCompatible, Preset = "openai", Name = "OpenAI", Vendor = "openai", Endpoint = "https://api.openai.com/v1/audio/speech", Enabled = true, CredentialId = "k3", AvailableModels = ["gpt-4o-mini-tts"] }
        ],
        VoiceLibrary =
        [
            new VoiceProfile { Id = "v1", Name = "温柔女声", ProviderId = "p1", ProviderKind = SpeechProviderKind.Fish, Vendor = "fish", VoiceId = "demo-voice-1" }
        ]
    };
    var main = new MainWindow(demo)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -9000,
        Top = -3000,
        ShowInTaskbar = false,
        ShowActivated = false
    };
    main.Show();
    main.NavAdvanced.IsChecked = true;
    Pump(350);
    var themes = new[]
    {
        (ThemeMode.Light, ThemeTint.Default, "light-default"),
        (ThemeMode.Light, ThemeTint.Pink, "light-pink"),
        (ThemeMode.Light, ThemeTint.Blue, "light-blue"),
        (ThemeMode.Light, ThemeTint.Green, "light-green"),
        (ThemeMode.Dark, ThemeTint.Pink, "dark-pink"),
        (ThemeMode.Dark, ThemeTint.Default, "dark-default"),
    };
    // Scroll to the 语音服务 card so both 外观 and API selection buttons are visible.
    main.ContentScroller.ScrollToVerticalOffset(360);
    Pump(200);
    foreach (var (mode, tint, tag) in themes)
    {
        Theme.Apply(new AppearanceSettings { Mode = mode, Tint = tint });
        Pump(200);
        Save(main, Path.Combine(output, $"settings-providers-{tag}.png"));
        // Verify programmatically that every "使用中" button uses the theme's Accent brush (not Positive green).
        var accentColor = Theme.ColorOf("Accent");
        var inUseButtons = Descendants(main).OfType<Button>().Where(b => Equals(b.Content, "使用中")).ToArray();
        Check(inUseButtons.Length == 2, $"[{tag}] found 2 使用中 buttons ({inUseButtons.Length})");
        foreach (var btn in inUseButtons)
        {
            var bg = (btn.Background as SolidColorBrush)?.Color;
            Check(bg == accentColor, $"[{tag}] 使用中 button matches Accent ({bg} == {accentColor})");
        }
    }
    main.Close();
}

void RenderAppHome()
{
    ImageSource MakeDemoAvatar(Color top, Color bottom, string glyph)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, 72, 72));
            var ft = new FormattedText(
                glyph,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                32,
                Brushes.White,
                1.0);
            dc.DrawText(ft, new Point((72 - ft.Width) / 2, (72 - ft.Height) / 2 - 1));
        }
        var bmp = new RenderTargetBitmap(72, 72, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    var mamaAvatar = MakeDemoAvatar(Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xEA, 0x58, 0x0C), "妈");
    var linAvatar = MakeDemoAvatar(Color.FromRgb(0x38, 0xBD, 0xF8), Color.FromRgb(0x25, 0x63, 0xEB), "林");

    void PopulateDemoConversation(MainWindow main, bool fullConversation)
    {
        var t0 = new DateTimeOffset(2026, 11, 16, 19, 18, 0, TimeSpan.FromHours(8));
        main.AddChatMessage("peer_0", "妈妈", "妈", mamaAvatar, "晚上回家吃饭吗？我炖了排骨汤，还买了一盒草莓。", false, t0);
        // Simulate first message going through synthesis -> playback -> read; next message must clear it.
        main.ShowTransitionalHint("正在合成…", TimeSpan.FromSeconds(4));
        main.ShowTransitionalHint("正在播放…", TimeSpan.FromSeconds(4));
        main.ShowTransitionalHint("已朗读", TimeSpan.FromSeconds(2.5));
        Check(main.RecordItems.Count(r => r.IsTransitional) == 1, "single transitional hint while active");

        main.AddChatMessage("peer_1", "小林", "林", linAvatar, "文件我已经发你微信邮箱了，有空看下第 3 页数据对不对。", false, t0.AddMinutes(1));
        Check(main.RecordItems.Count(r => r.IsTransitional) == 0, "new incoming message clears previous transitional hint");

        if (!fullConversation)
        {
            main.ShowTransitionalHint("正在合成…", TimeSpan.FromSeconds(4));
            return;
        }

        main.AddChatMessage("peer_0", "妈妈", "妈", mamaAvatar, "记得顺路把楼下快递柜里的包裹拿回来。", false, t0.AddMinutes(2));
        main.AddSystemNotice("提醒：小林在 3 分钟前给您发了 1 条消息", false, t0.AddMinutes(4));
        main.AddChatMessage("peer_1", "小林", "林", linAvatar, "发来一条新消息", true, t0.AddMinutes(5));
        main.AddChatMessage("peer_0", "妈妈", "妈", mamaAvatar, "汤快好了，大概二十分钟后开饭。", false, t0.AddMinutes(6));
        main.AddChatMessage("peer_1", "小林", "林", linAvatar, "发来一条新消息", true, t0.AddMinutes(7));
        main.AddSystemNotice("提醒：小林在 3 分钟前给您发了 1 条消息", false, t0.AddMinutes(8));
        main.AddChatMessage("peer_0", "妈妈", "妈", mamaAvatar, "对了，明早九点的会改到十点半了，在三楼大会议室，别跑空啦。", false, t0.AddMinutes(9));
        main.ShowTransitionalHint("正在合成…", TimeSpan.FromSeconds(4));
        Check(main.RecordItems.Count(r => r.IsTransitional) == 1 && main.RecordItems[^1].IsTransitional,
            "only latest message shows transitional hint at bottom");
    }

    LocalSettings SettingsWithContacts(int count, bool multiModel)
    {
        var models = multiModel ? new[] { "s2.1-pro-free", "s2-pro" } : new[] { "tts-1" };
        var kind = multiModel ? SpeechProviderKind.Fish : SpeechProviderKind.OpenAiCompatible;
        var endpoint = multiModel ? "https://api.fish.audio" : "https://api.example.com";
        var providers = new List<SpeechProviderProfile>
        {
            new() { Id = "p1", Kind = kind, Preset = multiModel ? "fish" : "openai", Name = "语音服务", Vendor = multiModel ? "fish" : "openai", Endpoint = endpoint, Enabled = true, CredentialId = "k1", Model = models[0], AvailableModels = models }
        };
        var voices = new List<VoiceProfile>
        {
            new() { Id = "v1", Name = "温柔女声", ProviderId = "p1", ProviderKind = kind, Vendor = multiModel ? "fish" : "openai", VoiceId = "voice1" }
        };
        string[] names = ["妈妈", "小林", "爸爸", "阿哲", "小雨", "姐姐", "爷爷", "奶奶"];
        var contacts = Enumerable.Range(0, count).Select(i => new ContactProfile
        {
            AccountId = "wxid_demo",
            ConversationId = $"peer_{i}",
            Name = names[i],
            Alias = $"wechat_{i}",
            Selected = true,
            VoiceProfileId = "v1"
        }).ToList();
        return new LocalSettings
        {
            SetupCompleted = true,
            WeChatRoot = @"C:\Demo\xwechat_files",
            WeChatAccount = "wxid_demo",
            Providers = providers,
            VoiceLibrary = voices,
            ContactProfiles = contacts
        };
    }

    foreach (var (label, count, multiModel, mode, height, theme) in new[]
    {
        ("home-few-no-scroll", 1, true, "few", 780.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
        ("home-1-default-light", 1, true, "full", 780.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
        ("home-2-filled-light", 2, false, "full", 780.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
        ("home-2-filled-pink", 2, false, "full", 780.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Pink }),
        ("home-2-filled-dark", 2, false, "full", 780.0, new AppearanceSettings { Mode = ThemeMode.Dark, Tint = ThemeTint.Default }),
        ("home-4-scroll-light", 4, true, "full", 780.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
        ("home-2-maximized-light", 2, false, "full", 1060.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
        ("home-6-maximized-scroll", 6, true, "full", 1060.0, new AppearanceSettings { Mode = ThemeMode.Light, Tint = ThemeTint.Default }),
    })
    {
        Theme.Apply(theme);
        var main = new MainWindow(SettingsWithContacts(count, multiModel))
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -9000,
            Top = -3000,
            Width = height > 800 ? 1280 : 940,
            Height = height,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        main.Show();
        Pump(300);
        main.SetPreviewAvatar(0, mamaAvatar);
        main.SetPreviewAvatar(1, linAvatar);
        PopulateDemoConversation(main, mode == "full");
        main.UpdateRecordsMaxHeight();
        Pump(350);
        main.UpdateLayout();
        var top = main.RecordsCard.TranslatePoint(new Point(0, 0), main.HomePanel).Y;
        var cardH = main.RecordsCard.ActualHeight;
        var listH = main.Results.ActualHeight;
        var maxH = main.Results.MaxHeight;
        var scrollerH = main.ContentScroller.ViewportHeight;
        var pageScrollable = main.ContentScroller.ScrollableHeight;
        var bottomGap = scrollerH - (top + cardH);
        var clearRect = new Rect(main.ClearButton.TranslatePoint(new Point(), main.RecordsCard),
            new Size(main.ClearButton.ActualWidth, main.ClearButton.ActualHeight));
        var innerScroller = Descendants(main.Results).OfType<ScrollViewer>().FirstOrDefault();
        var innerScrollable = innerScroller?.ScrollableHeight ?? 0;
        var bar = Descendants(main.Results).OfType<ScrollBar>().FirstOrDefault(s => s.Orientation == Orientation.Vertical);
        var barVisible = bar is not null && bar.IsVisible;
        var barRect = barVisible ? new Rect(bar!.TranslatePoint(new Point(), main.RecordsCard), new Size(bar.ActualWidth, bar.ActualHeight)) : Rect.Empty;
        Console.WriteLine($"[{label}] viewport={scrollerH:0.##} top={top:0.##} cardH={cardH:0.##} listH={listH:0.##} maxH={maxH:0.##} innerScroll={innerScrollable:0.##} pageScroll={pageScrollable:0.##} bottomGap={bottomGap:0.##} clear={clearRect.Left:0.##}..{clearRect.Right:0.##} bar={(barVisible ? $"{barRect.Left:0.##}..{barRect.Right:0.##}" : "hidden")}");
        if (count <= 2)
            Check(pageScrollable < 0.5, $"[{label}] Home page must NOT scroll (ScrollableHeight={pageScrollable:0.##})");
        else
            Check(pageScrollable > 0.5, $"[{label}] {count} contacts Home page DOES scroll (ScrollableHeight={pageScrollable:0.##})");
        if (mode == "few")
        {
            Check(innerScrollable < 0.5, $"[{label}] few messages must NOT scroll internally ({innerScrollable:0.##})");
            Check(!barVisible, $"[{label}] few messages must hide scrollbar");
        }
        if (height > 800 && mode == "full")
            Check(listH > 450, $"[{label}] tall/maximized window must expand records generously ({listH:0.##} > 450)");
        if (barVisible)
            Check(clearRect.Right + 2 <= barRect.Left, $"[{label}] ClearButton ({clearRect.Right:0.##}) must sit left of ScrollBar ({barRect.Left:0.##})");
        if (count > 2)
        {
            main.ContentScroller.ScrollToEnd();
            Pump(200);
        }
        Save(main, Path.Combine(output, label + ".png"));

        // Verify transitional hint auto-expires after a few seconds on the first test run.
        if (label == "home-1-default-light")
        {
            main.ShowTransitionalHint("已朗读", TimeSpan.FromMilliseconds(200));
            Pump(900);
            Check(main.RecordItems.Count(r => r.IsTransitional) == 0, "[auto-expire] transitional hint disappears after timer elapses");
        }
        main.Close();
        Pump(100);
    }
}

static ResourceDictionary AppResources()
{
    var folder = new DirectoryInfo(AppContext.BaseDirectory);
    while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "src", "VoiceBridge.App", "App.xaml")))
        folder = folder.Parent;
    if (folder is null) throw new FileNotFoundException("Run DialogPreview from inside the repository.");
    var text = File.ReadAllText(Path.Combine(folder.FullName, "src", "VoiceBridge.App", "App.xaml"));
    const string open = "<Application.Resources>", close = "</Application.Resources>";
    var start = text.IndexOf(open, StringComparison.Ordinal) + open.Length;
    var inner = text[start..text.IndexOf(close, StringComparison.Ordinal)];
    // The converters and attached properties App.xaml uses are public types of the app assembly.
    _ = typeof(SwitchMotion);
    return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
        "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
        "xmlns:local=\"clr-namespace:VoiceBridge.App;assembly=WeChatVoiceBridge\">" + inner + "</ResourceDictionary>");
}

static IEnumerable<(TextBlock Block, int Index, double Top, double Height)> Lines(StackPanel content)
{
    foreach (var block in Descendants(content).OfType<TextBlock>().Where(block => block.Text != "•"))
    {
        var pitch = double.IsNaN(block.LineHeight) ? block.FontFamily.LineSpacing * block.FontSize : block.LineHeight;
        var count = Math.Max(1, (int)Math.Round(block.ActualHeight / pitch));
        var top = content.Margin.Top + block.TranslatePoint(new Point(), content).Y;
        for (var index = 0; index < count; index++)
            yield return (block, index, top + index * block.ActualHeight / count, block.ActualHeight / count);
    }
}

static T Named<T>(DependencyObject root, string name) where T : FrameworkElement =>
    Descendants(root).OfType<T>().First(element => AutomationProperties.GetName(element) == name);

static IEnumerable<DependencyObject> Descendants(DependencyObject root)
{
    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
    {
        var child = VisualTreeHelper.GetChild(root, index);
        yield return child;
        foreach (var deeper in Descendants(child)) yield return deeper;
    }
}

static string Label(object item) => item.GetType().GetProperty("Label")?.GetValue(item) as string ?? item.ToString() ?? "";

static string Text(Button button) => button.Content as string ?? "";

static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

static void Menu(ComboBox combo, string path)
{
    combo.IsDropDownOpen = true;
    Pump(500);
    var popup = (Popup)combo.Template.FindName("PART_Popup", combo);
    if (popup.Child is FrameworkElement menu)
    {
        Save(menu, path);
        // A long menu opens at the chosen item; its end holds the action row.
        if (Descendants(menu).OfType<ScrollViewer>().FirstOrDefault() is { ScrollableHeight: > 0 } list)
        {
            list.ScrollToEnd();
            Pump(400);
            Save(menu, Path.ChangeExtension(path, null) + "-end.png");
        }
    }
    combo.IsDropDownOpen = false;
    Pump(300);
}

static void Pump(int milliseconds)
{
    var frame = new DispatcherFrame();
    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
    timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
    timer.Start();
    Dispatcher.PushFrame(frame);
}

static void Save(FrameworkElement element, string path)
{
    var root = element is Window { Content: FrameworkElement inner } ? inner : element;
    var size = new Size(root.ActualWidth, root.ActualHeight);
    var visual = new DrawingVisual();
    using (var context = visual.RenderOpen())
    {
        // The page the dialog opens over, in the theme in use.
        context.DrawRectangle((Brush)Application.Current.Resources["SidebarBg"], null, new Rect(size));
        context.DrawRectangle(new VisualBrush(root), null, new Rect(size));
    }
    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * 2), (int)Math.Ceiling(size.Height * 2), 192, 192, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var stream = File.Create(path);
    encoder.Save(stream);
    Console.WriteLine($"saved {Path.GetFileName(path)} ({bitmap.PixelWidth}x{bitmap.PixelHeight})");
}

/// <summary>A real left click where the pointer already is (it is never moved).</summary>
internal static class RealMouse
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Spot { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Spot spot);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Spot spot);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    public static Point Position() => GetCursorPos(out var spot) ? new Point(spot.X, spot.Y) : new Point();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);

    private delegate bool EnumProc(IntPtr window, IntPtr data);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc proc, IntPtr data);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Box { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Box box);

    /// <summary>Visible top-level windows of input method processes, with their screen rectangles.</summary>
    public static IEnumerable<string> InputMethodWindows()
    {
        var found = new List<string>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window)) return true;
            GetWindowThreadProcessId(window, out var pid);
            string process;
            try { process = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch (ArgumentException) { return true; }
            if (!System.Text.RegularExpressions.Regex.IsMatch(process, "wetype|ChsIME|TextInputHost|ImeBroker|ctfmon", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return true;
            GetWindowRect(window, out var box);
            var name = new System.Text.StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            found.Add($"{process} ({name}) {box.Left},{box.Top} – {box.Right},{box.Bottom}");
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Which top-level window owns a screen point (device pixels), and whose it is.</summary>
    public static string Describe(Point screen)
    {
        var top = GetAncestor(WindowFromPoint(new Spot { X = (int)screen.X, Y = (int)screen.Y }), 2);
        GetWindowThreadProcessId(top, out var pid);
        var name = new System.Text.StringBuilder(128);
        GetClassName(top, name, name.Capacity);
        string process;
        try { process = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch (ArgumentException) { process = "?"; }
        return $"{process} ({name}){(pid == Environment.ProcessId ? " = this card" : "")}";
    }

    /// <summary>Whether the top-level window under the pointer is this one.</summary>
    public static bool Over(IntPtr window) =>
        GetCursorPos(out var spot) && GetAncestor(WindowFromPoint(spot), 2) == window;

    public static void Down() => mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);

    public static void Up() => mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
}
