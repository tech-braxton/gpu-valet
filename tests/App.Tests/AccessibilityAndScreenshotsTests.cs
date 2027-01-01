using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.App.Theming;
using GpuValet.App.Tray;
using GpuValet.App.ViewModels;
using GpuValet.App.Views;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.App.Tests;

[TestClass]
public class AccessibilityAndScreenshotsTests
{
    public TestContext? TestContext { get; set; }

    [TestMethod]
    public void EveryControlHasScreenReaderNameKeyboardAccessAndSafeDefaults()
    {
        StaRunner.Run(() =>
        {
            var client = new StubServiceClient();
            using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
            var window = new MainWindow(vm, hasTrayIcon: false);
            try
            {
                var root = PrepareForRender(window, AppThemeMode.Light, 560, 740);

                // Check Overview, Trial (all 4 stages), GpuUsers, Wakes, and Help.
                ConfigureOverviewReady(vm);
                AssertAccessibilityAndKeyboard(root, "Overview");
                var trackingLink = FindVisualChildren<Button>(root).Single(b => b.Name == "TrackingWakesLink");
                Assert.IsFalse(IsEffectivelyVisible(trackingLink, root), "Tracking wakes line must stay hidden while off.");

                ConfigureOverviewTrackingWakes(vm);
                AssertAccessibilityAndKeyboard(root, "Overview-TrackingWakes");
                Assert.IsTrue(IsEffectivelyVisible(trackingLink, root), "Tracking wakes line must show while TracksWakes is true.");
                StringAssert.StartsWith(AutomationProperties.GetName(trackingLink), "Tracking wakes");
                trackingLink.Command.Execute(null);
                Assert.AreEqual(AppPage.Wakes, vm.ActivePage);

                // At the size that the window opens with, what is in the way and the button are both on the screen.
                ConfigureOverviewInTheWay(vm);
                AssertAccessibilityAndKeyboard(root, "Overview-InTheWay");
                var opening = PrepareForRender(window, AppThemeMode.Light, window.Width, 520);      // 560 with the title bar
                var main = FindVisualChildren<Button>(opening).Single(b => AutomationProperties.GetName(b) == "Park GPU" && IsEffectivelyVisible(b, opening));
                var footer = opening.ActualHeight - 33;
                var bottom = main.TransformToAncestor(opening).Transform(new Point(0, main.ActualHeight)).Y;
                Assert.IsTrue(bottom <= footer, $"Park GPU ends at {bottom:0}, below the visible part ({footer:0}).");
                StringAssert.Contains(AutomationProperties.GetHelpText(main), "PhotoEditor");
                root = PrepareForRender(window, AppThemeMode.Light, 560, 740);

                ConfigureTrialReadiness(vm);
                AssertAccessibilityAndKeyboard(root, "Trial-Readiness");

                ConfigureTrialConsent(vm, SigningRoute.LocalCertificate);
                AssertAccessibilityAndKeyboard(root, "Trial-Consent");
                var startButton = FindVisualChildren<Button>(root).Single(b => b.Name == "StartTrialButton");
                Assert.IsFalse(startButton.IsDefault, "Consent Start trial button must NOT be selected by default.");

                ConfigureTrialProgress(vm);
                AssertAccessibilityAndKeyboard(root, "Trial-Progress");
                var progress = FindVisualChildren<ProgressBar>(root).Single();
                Assert.IsFalse(progress.IsIndeterminate, "Trial progress bar must not animate.");

                ConfigureTrialResult(vm);
                AssertAccessibilityAndKeyboard(root, "Trial-Result");

                ConfigureGpuUsers(vm);
                AssertAccessibilityAndKeyboard(root, "GpuUsers");
                var keepBtn = FindVisualChildren<Button>(root).Single(b => b.Name == "KeepAppsOpenButton");
                var forceBtn = FindVisualChildren<Button>(root).Single(b => b.Name == "ForceCloseAppsButton");
                Assert.AreSame(keepBtn.FindResource("PrimaryButtonStyle"), keepBtn.Style, "Keep apps open must be the highlighted choice.");
                Assert.AreSame(forceBtn.FindResource("SecondaryButtonStyle"), forceBtn.Style, "Force close must be a plain secondary button.");
                Assert.AreEqual(root.FindResource("AccentBrush"), keepBtn.Background, "Keep apps open must render with the accent highlight.");
                Assert.AreNotEqual(root.FindResource("AccentBrush"), forceBtn.Background, "Force close must not use the primary accent highlight.");
                Assert.IsFalse(forceBtn.IsDefault, "Force close button must not be default.");

                ConfigureWakes(vm);
                AssertAccessibilityAndKeyboard(root, "Wakes-On");
                var sw = FindVisualChildren<ToggleSwitch>(root).Single();
                Assert.AreEqual("Track wakes", AutomationProperties.GetName(sw));
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(sw);
                var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle);
                Assert.AreEqual(ToggleState.On, toggle.ToggleState);
                var clearBtn = FindVisualChildren<Button>(root).Single(b => b.Content is string s && s == "Clear" && IsEffectivelyVisible(b, root));
                StringAssert.StartsWith(AutomationProperties.GetName(clearBtn), "Clear");
                foreach (var text in FindVisualChildren<TextBlock>(root).Where(t => IsEffectivelyVisible(t, root)).Select(t => t.Text))
                {
                    foreach (var removed in new[] { "woke up less often", "woke up more often", "No clear difference", "Start the count anew", "at least 30 minutes", "Counting since" })
                    {
                        Assert.IsFalse(text.IndexOf(removed, StringComparison.OrdinalIgnoreCase) >= 0, $"Removed text found on Wakes: {text}");
                    }
                }

                ConfigureWakesOffWithResults(vm);
                AssertAccessibilityAndKeyboard(root, "Wakes-Off-Results");
                Assert.AreEqual(ToggleState.Off, toggle.ToggleState);

                ConfigureWakesOff(vm);
                AssertAccessibilityAndKeyboard(root, "Wakes-Off");
                Assert.AreEqual(ToggleState.Off, toggle.ToggleState);

                // Refused TrackWakes via the switch leaves ToggleState Off and shows ErrorBanner.
                client.Responder = (cmd, _) => cmd == Command.TrackWakes
                    ? new CommandReply(Refusal.Failed)
                    : new CommandReply(Refusal.None, client.NextWakes.ToFields());
                toggle.Toggle();
                Pump();
                root.UpdateLayout();
                Assert.AreEqual(ToggleState.Off, toggle.ToggleState);
                Assert.IsTrue(vm.Wakes.HasErrorBanner);
                client.Responder = null;

                ConfigureHelp(vm);
                AssertAccessibilityAndKeyboard(root, "Help");

            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    /// <summary>The smallest window, which is also what 300% scaling leaves. Every message has to fit: nothing scrolls sideways.</summary>
    [TestMethod]
    public void NoTextIsCutOffInTheSmallestWindow()
    {
        StaRunner.Run(() =>
        {
            var client = new StubServiceClient();
            using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => PreviewNowUtc);
            var window = new MainWindow(vm, hasTrayIcon: false);
            try
            {
                var (width, height) = (window.MinWidth, window.MinHeight);
                var root = PrepareForRender(window, AppThemeMode.Light, width, height);
                void Look(string what)
                {
                    Pump();
                    root.UpdateLayout();
                    foreach (var text in FindVisualChildren<TextBlock>(root).Where(t => t.Text.Length > 0 && IsEffectivelyVisible(t, root)))
                    {
                        Assert.IsNull(LayoutInformation.GetLayoutClip(text), $"cut off on {what}: {text.Text}");
                        var right = text.TransformToAncestor(root).Transform(new Point(text.ActualWidth, 0)).X;
                        Assert.IsTrue(right <= width + 0.5, $"{right - width:0} too far to the right on {what}: {text.Text}");
                    }
                }

                foreach (var (name, configure) in new (string, Action<MainViewModel>)[]
                {
                    ("first run", ConfigureOverviewFirstRun), ("ready", ConfigureOverviewReady), ("in the way", ConfigureOverviewInTheWay), ("all open", ConfigureOverviewAllOpen), ("connection late", ConfigureOverviewConnectionLate), ("parked", ConfigureOverviewParkedOff), ("driver missing", ConfigureOverviewOriginalDriverMissing),
                    ("replaced", ConfigureOverviewReplaced), ("update", ConfigureOverviewUpdateFinished), ("restart", ConfigureOverviewRestartNeeded), ("readiness", ConfigureTrialReadiness),
                    ("consent", m => ConfigureTrialConsent(m, SigningRoute.LocalCertificate)), ("progress", ConfigureTrialProgress), ("result", ConfigureTrialResult), ("apps", ConfigureGpuUsers), ("apps after a refusal", ConfigureGpuUsersAfterRefusal), ("wakes on", ConfigureWakes), ("wakes on long", ConfigureWakesLongRunning), ("wakes off", ConfigureWakesOff), ("wakes off with results", ConfigureWakesOffWithResults), ("wakes not watching", ConfigureWakesNotWatching), ("help", ConfigureHelp),
                })
                {
                    configure(vm);
                    Look(name);
                }

                ConfigureOverviewReady(vm);
                foreach (var refusal in Enum.GetValues(typeof(Refusal)).Cast<Refusal>().Where(r => r != Refusal.None))
                {
                    client.EmitStatus(new Status
                    {
                        State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test", LastOperation = OperationKind.Park, LastOutcome = Outcome.Failed, LastRefusal = refusal,
                        LastFinished = new DateTime(2026, 12, 28, 10, (int)refusal, 0, DateTimeKind.Utc),
                    });
                    Assert.IsTrue(vm.HasAlertBanner, refusal.ToString());
                    Look($"refusal {refusal}");
                }
                foreach (OperationStep step in Enum.GetValues(typeof(OperationStep)))
                {
                    vm.ApplyStatusDirect(new Status { State = ServiceState.BringingBack, Operation = OperationKind.PauseForUpdate, Step = step, SecondsLeft = 95, ServiceVersion = "0.1.0-test" });
                    Look($"step {step}");
                }
            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    /// <summary>The report is the third card of Help, and people who ask for it should not have to look for it.</summary>
    [TestMethod]
    public void ShareCompatibilityReportShowsTheReport()
    {
        StaRunner.Run(() =>
        {
            using var vm = new MainViewModel(new StubServiceClient(), new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
            var window = new MainWindow(vm, hasTrayIcon: false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -9000, Top = -9000, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                ConfigureTrialResult(vm);
                Pump();
                vm.Trial.OpenCompatibilityReportCommand.Execute(null);
                Pump();
                window.UpdateLayout();
                Assert.AreEqual("ReportHeading", (System.Windows.Input.FocusManager.GetFocusedElement(window) as FrameworkElement)?.Name);
                Assert.IsTrue(((ScrollViewer)window.FindName("MainScrollViewer")!).VerticalOffset > 100);
            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    /// <summary>Runs what waits in the queue of the window.</summary>
    private static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    [TestMethod]
    public void FocusMovesToTheHeadingOfEachTrialStep()
    {
        StaRunner.Run(() =>
        {
            using var vm = new MainViewModel(new StubServiceClient(), new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
            // Off the screen, and without taking the focus from whoever works at this PC.
            var window = new MainWindow(vm, hasTrayIcon: false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -9000, Top = -9000, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                ConfigureTrialReadiness(vm);
                foreach (var (stage, heading) in new[] { (TrialStage.Consent, "ConsentHeading"), (TrialStage.Progress, "ProgressHeading"), (TrialStage.Result, "ResultHeading"), (TrialStage.Readiness, "ReadinessHeading") })
                {
                    vm.Trial.Stage = stage;
                    Pump();
                    Assert.AreEqual(heading, (System.Windows.Input.FocusManager.GetFocusedElement(window) as FrameworkElement)?.Name);
                }
            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    [TestMethod]
    public void WakeSwitchKeepsKeyboardFocusDuringRefreshAndToggle()
    {
        StaRunner.Run(() =>
        {
            var client = new StubServiceClient();
            using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => PreviewNowUtc);
            var window = new MainWindow(vm, hasTrayIcon: false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -9000, Top = -9000, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                ConfigureWakesOffWithResults(vm);
                Pump();
                window.UpdateLayout();

                var sw = FindVisualChildren<ToggleSwitch>(window).Single();
                Assert.IsTrue(sw.Focus());
                Pump();
                Assert.AreSame(sw, System.Windows.Input.FocusManager.GetFocusedElement(window));

                // Silent refresh must not disable the switch or drop its keyboard focus.
                var refreshWait = new System.Threading.Tasks.TaskCompletionSource<CommandReply>();
                client.AsyncResponder = (cmd, _) => cmd == Command.GetWakes
                    ? refreshWait.Task
                    : System.Threading.Tasks.Task.FromResult(new CommandReply(Refusal.None));
                var refreshTask = vm.LookAtWakesAsync();
                Pump();
                Assert.IsTrue(sw.IsEnabled);
                Assert.AreSame(sw, System.Windows.Input.FocusManager.GetFocusedElement(window));
                refreshWait.SetResult(new CommandReply(Refusal.None, SampleWakesReport(tracking: false).ToFields()));
                refreshTask.GetAwaiter().GetResult();
                Pump();
                Assert.AreSame(sw, System.Windows.Input.FocusManager.GetFocusedElement(window));

                // Operating the switch while its command is in flight keeps it enabled, keeps focus,
                // and ignores a second press until answered.
                var trackWait = new System.Threading.Tasks.TaskCompletionSource<CommandReply>();
                client.NextWakes = SampleWakesReport(tracking: true);
                client.AsyncResponder = (cmd, _) => cmd switch
                {
                    Command.TrackWakes => trackWait.Task,
                    Command.GetWakes => System.Threading.Tasks.Task.FromResult(new CommandReply(Refusal.None, client.NextWakes.ToFields())),
                    _ => System.Threading.Tasks.Task.FromResult(new CommandReply(Refusal.None)),
                };
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(sw);
                var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle);
                toggle.Toggle();
                Pump();
                Assert.IsTrue(sw.IsEnabled);
                Assert.AreEqual(ToggleState.Off, toggle.ToggleState, "visible state still follows the service");
                Assert.AreSame(sw, System.Windows.Input.FocusManager.GetFocusedElement(window));

                toggle.Toggle();
                Pump();
                Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.TrackWakes), "second press ignored while command is under way");

                trackWait.SetResult(new CommandReply(Refusal.None));
                Pump();
                Assert.AreEqual(ToggleState.On, toggle.ToggleState);
                Assert.AreSame(sw, System.Windows.Input.FocusManager.GetFocusedElement(window));
            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    [TestMethod]
    public void ScreenReadersHearChangesValuesAndTheOpenPage()
    {
        StaRunner.Run(() =>
        {
            var client = new StubServiceClient();
            using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
            var window = new MainWindow(vm, hasTrayIcon: false);
            var said = new List<string>();
            void Listen(string text) => said.Add(text);
            Announcer.Announced += Listen;
            try
            {
                var root = PrepareForRender(window, AppThemeMode.Light, 560, 740);
                List<string> After(Action change)
                {
                    Pump();
                    said.Clear();
                    change();
                    Pump();
                    root.UpdateLayout();
                    return said.ToList();
                }
                Status S(ServiceState state, OperationKind operation = OperationKind.None, OperationStep step = OperationStep.None) =>
                    new() { State = state, Operation = operation, Step = step, TrialPassed = true, OnCharger = false, Watts = 14.2, ServiceVersion = "0.1.0-test" };
                client.EmitStatus(S(ServiceState.Normal));

                var parking = After(() => client.EmitStatus(S(ServiceState.Parking, OperationKind.Park, OperationStep.WakingGpu)));
                CollectionAssert.IsSubsetOf(new[] { "Parking your NVIDIA GPU.", "Parking: Waking the GPU before switching" }, parking);
                Assert.AreEqual(0, After(() => client.EmitStatus(S(ServiceState.Parking, OperationKind.Park, OperationStep.WakingGpu))).Count, "nothing new");

                client.EmitStatus(S(ServiceState.Normal));
                client.Responder = (_, _) => new CommandReply(Refusal.DisplayAttached);
                CollectionAssert.Contains(After(() => vm.ParkCommand.Execute(null)), "A display is connected to the NVIDIA GPU.", "a refusal");
                client.Responder = null;

                // The value, and not only what it is.
                var names = FindVisualChildren<TextBlock>(root).Select(AutomationProperties.GetName).ToList();
                CollectionAssert.IsSubsetOf(new[] { "Battery draw now: 14.2 W", "Average battery draw: 14.2 W" }, names);

                // Only the open page speaks.
                vm.ActivePage = AppPage.Help;
                Assert.AreEqual(0, After(() => client.EmitStatus(S(ServiceState.Parking, OperationKind.Park, OperationStep.WakingGpu))).Count);

                var selected = FindVisualChildren<NavButton>(root).Select(b => System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(b))
                    .Where(p => ((System.Windows.Automation.Provider.ISelectionItemProvider)p.GetPattern(System.Windows.Automation.Peers.PatternInterface.SelectionItem)).IsSelected).ToList();
                Assert.AreEqual("Help and recovery", selected.Single().GetName());
                Assert.AreEqual(System.Windows.Automation.Peers.AutomationControlType.TabItem, selected.Single().GetAutomationControlType());
            }
            finally
            {
                Announcer.Announced -= Listen;
                window.CloseWithoutQuestions();
            }
        });
    }

    [TestMethod]
    public void LiveHighContrastUsesWindowsSystemColorsAndScreenshotsUseFixedPalette()
    {
        StaRunner.Run(() =>
        {
            var systemDict = new ResourceDictionary();
            ThemeManager.ApplySystemHighContrast(systemDict);
            Assert.AreSame(SystemColors.WindowBrush, systemDict["SurfaceCanvasBrush"]);
            Assert.AreSame(SystemColors.WindowTextBrush, systemDict["InkPrimaryBrush"]);
            Assert.AreSame(SystemColors.HighlightBrush, systemDict["AccentBrush"]);
            Assert.AreSame(SystemColors.HighlightTextBrush, systemDict["AccentTextBrush"]);

            var fixedDict = new ResourceDictionary();
            ThemeManager.Apply(fixedDict, AppThemeMode.HighContrast, useSystemHighContrastColors: false);
            var bg = (SolidColorBrush)fixedDict["SurfaceCanvasBrush"];
            Assert.AreEqual(Colors.Black, bg.Color);
        });
    }

    [TestMethod]
    public void AllThemeTextContrastPairsMeetAtLeastFourPointFiveToOne()
    {
        var pairs = new (string Fg, string Bg)[]
        {
            ("InkPrimaryBrush", "SurfaceCanvasBrush"),
            ("InkPrimaryBrush", "SurfaceCardBrush"),
            ("InkPrimaryBrush", "SurfaceSubtleBrush"),
            ("InkPrimaryBrush", "SurfaceInputBrush"),
            ("InkPrimaryBrush", "SecondaryButtonBgBrush"),
            ("InkSecondaryBrush", "SurfaceCanvasBrush"),
            ("InkSecondaryBrush", "SurfaceCardBrush"),
            ("InkSecondaryBrush", "SurfaceSubtleBrush"),
            ("InkSecondaryBrush", "SurfaceFooterBrush"),
            ("AccentTextBrush", "AccentBrush"),
            ("AccentTextBrush", "AccentHoverBrush"),
            ("DisabledButtonFgBrush", "DisabledButtonBgBrush"),
            ("BadgeNormalFgBrush", "BadgeNormalBgBrush"),
            ("BadgeParkedFgBrush", "BadgeParkedBgBrush"),
            ("BadgeTurningOffFgBrush", "BadgeTurningOffBgBrush"),
            ("BadgeBusyFgBrush", "BadgeBusyBgBrush"),
            ("BadgeWarningFgBrush", "BadgeWarningBgBrush"),
            ("BadgeErrorFgBrush", "BadgeErrorBgBrush"),
            ("BadgeDisconnectedFgBrush", "BadgeDisconnectedBgBrush"),
        };

        StaRunner.Run(() =>
        {
            foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark, AppThemeMode.HighContrast })
            {
                var dict = new ResourceDictionary();
                ThemeManager.Apply(dict, mode, useSystemHighContrastColors: false);
                foreach (var (fgKey, bgKey) in pairs)
                {
                    var fg = ((SolidColorBrush)dict[fgKey]).Color;
                    var bg = ((SolidColorBrush)dict[bgKey]).Color;
                    var ratio = ContrastRatio(fg, bg);
                    Assert.IsTrue(
                        ratio >= 4.5,
                        $"Theme {mode}: {fgKey} ({fg}) on {bgKey} ({bg}) has contrast {ratio:0.00}:1 (< 4.5:1).");
                }
            }
        });
    }

    [TestMethod]
    public void MotionStopsDuringTrialMeasurementAndWhenWindowsAnimationsAreOff()
    {
        try
        {
            MotionHelper.SystemAnimationsOverride = () => true;
            Assert.IsTrue(MotionHelper.ShouldAnimate(animationsAllowedByState: true));
            Assert.IsFalse(MotionHelper.ShouldAnimate(animationsAllowedByState: false));

            MotionHelper.SystemAnimationsOverride = () => false;
            Assert.IsFalse(MotionHelper.ShouldAnimate(animationsAllowedByState: true));
            Assert.IsFalse(MotionHelper.ShouldAnimate(animationsAllowedByState: false));
        }
        finally
        {
            MotionHelper.SystemAnimationsOverride = null;
        }
    }

    [TestMethod]
    public void EmbeddedAppIconContainsAllEightRequiredSizesAndLoadsOnMainWindow()
    {
        var expectedSizes = new[] { 16, 20, 24, 32, 40, 48, 64, 256 };
        var assembly = typeof(MainWindow).Assembly;
        using var stream = assembly.GetManifestResourceStream("GpuValet.App.Assets.GpuValet.ico");
        Assert.IsNotNull(stream, "GpuValet.ico must be embedded in GpuValet.exe.");

        var decoder = new IconBitmapDecoder(stream!, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var actualSizes = decoder.Frames.Select(f => f.PixelWidth).OrderBy(s => s).ToArray();
        CollectionAssert.AreEqual(expectedSizes, actualSizes, "GpuValet.ico must contain 16, 20, 24, 32, 40, 48, 64 and 256 px frames.");
        Assert.IsTrue(decoder.Frames.All(f => f.PixelWidth == f.PixelHeight), "All icon frames must be square.");

        StaRunner.Run(() =>
        {
            var client = new StubServiceClient();
            using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
            var window = new MainWindow(vm, hasTrayIcon: false);
            try
            {
                Assert.IsNotNull(window.Icon, "MainWindow must load the embedded Valet Tag window icon.");
            }
            finally
            {
                window.CloseWithoutQuestions();
            }
        });
    }

    [TestMethod]
    public void TrayIconsRenderDistinctNonColourSilhouettesAcrossLightDarkAndScaling()
    {
        var states = (StatusBadgeKind[])Enum.GetValues(typeof(StatusBadgeKind));
        var sizes = new[] { 16, 24, 32, 48 };
        var themes = new[] { TaskbarTheme.Light, TaskbarTheme.Dark, TaskbarTheme.HighContrast };

        foreach (var size in sizes)
        {
            foreach (var theme in themes)
            {
                var masks = new Dictionary<StatusBadgeKind, bool[]>();
                foreach (var state in states)
                {
                    using var bmp = TrayIconFactory.RenderBitmap(state, size, theme);
                    Assert.AreEqual(size, bmp.Width);
                    Assert.AreEqual(size, bmp.Height);

                    var mask = new bool[size * size];
                    var opaqueCount = 0;
                    for (var y = 0; y < size; y++)
                    {
                        for (var x = 0; x < size; x++)
                        {
                            var px = bmp.GetPixel(x, y);
                            var lit = px.A >= 96;
                            mask[(y * size) + x] = lit;
                            if (lit) opaqueCount++;
                        }
                    }

                    Assert.IsTrue(opaqueCount >= size, $"Tray icon {state} at {size}px ({theme}) rendered nearly empty.");
                    masks[state] = mask;
                }

                // Every state pair must differ visibly by shape/fill alone (without relying on colour).
                for (var i = 0; i < states.Length; i++)
                {
                    for (var j = i + 1; j < states.Length; j++)
                    {
                        var a = masks[states[i]];
                        var b = masks[states[j]];
                        var diff = 0;
                        for (var k = 0; k < a.Length; k++)
                        {
                            // For filled states with cutouts (ParkedOff, Error), alpha is solid across the tag while
                            // interior luminance carries the cutout glyph; check full grayscale contrast below too.
                            if (a[k] != b[k]) diff++;
                        }

                        using var bmpA = TrayIconFactory.RenderBitmap(states[i], size, theme);
                        using var bmpB = TrayIconFactory.RenderBitmap(states[j], size, theme);
                        var lumaDiff = 0;
                        for (var y = 0; y < size; y++)
                        {
                            for (var x = 0; x < size; x++)
                            {
                                var pa = bmpA.GetPixel(x, y);
                                var pb = bmpB.GetPixel(x, y);
                                var la = pa.A < 64 ? -1 : ((pa.R * 299) + (pa.G * 587) + (pa.B * 114)) / 1000;
                                var lb = pb.A < 64 ? -1 : ((pb.R * 299) + (pb.G * 587) + (pb.B * 114)) / 1000;
                                if ((la < 0) != (lb < 0) || Math.Abs(la - lb) > 45)
                                {
                                    lumaDiff++;
                                }
                            }
                        }

                        var threshold = Math.Max(4, (size * size) / 36);
                        Assert.IsTrue(
                            Math.Max(diff, lumaDiff) >= threshold,
                            $"Tray icons {states[i]} and {states[j]} at {size}px ({theme}) are too similar without colour (alphaDiff={diff}, lumaDiff={lumaDiff}).");
                    }
                }
            }
        }
    }

    private static double ContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linear(c.R)) + (0.7152 * Linear(c.G)) + (0.0722 * Linear(c.B));
    }

    [TestMethod]
    public void RendersEveryScreenInLightDarkAndHighContrastAt100And200Percent()
    {
        var outDir = ResolveScreenshotOutputDirectory();
        Directory.CreateDirectory(outDir);

        var screens = new (string Name, Action<MainViewModel> Configure, int Height)[]
        {
            ("main-first-run", ConfigureOverviewFirstRun, 980),
            ("main-normal", ConfigureOverviewReady, 760),
            ("main-normal-open", ConfigureOverviewAllOpen, 1120),
            ("main-connection-late", ConfigureOverviewConnectionLate, 560),
            ("main-in-the-way", ConfigureOverviewInTheWay, 560),
            ("main-parked-off", ConfigureOverviewParkedOff, 590),
            ("main-parked-turning-off", ConfigureOverviewParkedTurningOff, 590),
            ("main-driver-missing", ConfigureOverviewOriginalDriverMissing, 660),
            ("main-replaced", ConfigureOverviewReplaced, 660),
            ("main-update-finished", ConfigureOverviewUpdateFinished, 590),
            ("main-restart-needed", ConfigureOverviewRestartNeeded, 660),
            ("main-disconnected", ConfigureOverviewDisconnected, 560),
            ("trial-readiness", ConfigureTrialReadiness, 820),
            ("trial-consent-local", vm => ConfigureTrialConsent(vm, SigningRoute.LocalCertificate), 1260),
            ("trial-progress", ConfigureTrialProgress, 580),
            ("trial-result", ConfigureTrialResult, 720),
            ("gpu-users", ConfigureGpuUsers, 760),
            ("gpu-users-refused", ConfigureGpuUsersAfterRefusal, 680),
            ("wakes-on", ConfigureWakes, 1100),
            ("wakes-off", ConfigureWakesOff, 460),
            ("wakes-off-results", ConfigureWakesOffWithResults, 1100),
            ("help-recovery", ConfigureHelp, 1660),
        };

        var themes = new (string Label, AppThemeMode Mode)[]
        {
            ("light", AppThemeMode.Light),
            ("dark", AppThemeMode.Dark),
            ("contrast", AppThemeMode.HighContrast),
        };

        var scales = new (string Label, double Dpi, int Multiplier)[]
        {
            ("100", 96.0, 1),
            ("200", 192.0, 2),
        };

        var renderedCount = 0;

        StaRunner.Run(() =>
        {
            foreach (var screen in screens)
            {
                foreach (var theme in themes)
                {
                    var client = new StubServiceClient();
                    using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => PreviewNowUtc);
                    screen.Configure(vm);
                    var window = new MainWindow(vm, hasTrayIcon: false);
                    try
                    {
                        var root = PrepareForRender(window, theme.Mode, 580, screen.Height);
                        foreach (var scale in scales)
                        {
                            var pixelWidth = 580 * scale.Multiplier;
                            var pixelHeight = screen.Height * scale.Multiplier;
                            var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, scale.Dpi, scale.Dpi, PixelFormats.Pbgra32);
                            rtb.Render(root);

                            var fileName = $"{screen.Name}-{theme.Label}-{scale.Label}.png";
                            var filePath = Path.Combine(outDir, fileName);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(rtb));
                            using (var fs = File.Create(filePath))
                            {
                                encoder.Save(fs);
                            }

                            var info = new FileInfo(filePath);
                            Assert.IsTrue(info.Exists && info.Length > 1000, $"Screenshot {fileName} is missing or too small.");
                            AssertHasVisualVariance(rtb, fileName);

                            TestContext?.AddResultFile(filePath);
                            renderedCount++;
                        }
                    }
                    finally
                    {
                        window.CloseWithoutQuestions();
                    }
                }
            }
        });

        Assert.AreEqual(screens.Length * themes.Length * scales.Length, renderedCount);
    }

    private static FrameworkElement PrepareForRender(MainWindow window, AppThemeMode mode, double width, double height)
    {
        // Use the fixed high-contrast palette for deterministic CI screenshots; live Windows High Contrast uses SystemColors.
        window.ApplyTheme(mode, lockTheme: true, useSystemHighContrastColors: false);
        var root = (FrameworkElement)window.FindName("RootLayout")!;
        root.Resources = window.Resources;
        root.DataContext = window.ViewModel;
        root.Width = width;
        root.Height = height;
        // Two-pass layout ensures wrapped TextBlocks inside ScrollViewer settle cleanly before rendering.
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        return root;
    }

    private static void AssertAccessibilityAndKeyboard(FrameworkElement root, string screenName)
    {
        root.UpdateLayout();
        var interactive = FindVisualChildren<Control>(root)
            .Where(c => IsEffectivelyVisible(c, root)
                        && (c is Button || c is CheckBox || c is TextBox || c is ProgressBar)
                        && c.TemplatedParent is not ScrollBar)
            .ToList();

        Assert.IsTrue(interactive.Count > 0, $"No interactive controls found on {screenName}.");

        foreach (var ctrl in interactive)
        {
            var autoName = AutomationProperties.GetName(ctrl);
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(autoName),
                $"Control {ctrl.GetType().Name} (Name='{ctrl.Name}') on {screenName} is missing AutomationProperties.Name.");

            // Voice control: people say what they see.
            if (ctrl is ButtonBase { Content: string { Length: > 0 } label })
            {
                StringAssert.StartsWith(autoName, label, $"on {screenName}");
            }

            if (ctrl is ButtonBase || ctrl is TextBox)
            {
                Assert.IsTrue(ctrl.Focusable, $"Interactive control '{autoName}' on {screenName} must be focusable.");
                Assert.IsTrue(ctrl.IsTabStop, $"Interactive control '{autoName}' on {screenName} must be a keyboard tab stop.");
            }
        }
    }

    private static void AssertHasVisualVariance(RenderTargetBitmap rtb, string fileName)
    {
        var stride = rtb.PixelWidth * 4;
        var pixels = new byte[stride * rtb.PixelHeight];
        rtb.CopyPixels(pixels, stride, 0);

        // Sample across the bitmap to prove it is not blank or a single flat colour.
        var firstR = pixels[2];
        var firstG = pixels[1];
        var firstB = pixels[0];
        var distinctFound = false;
        for (var i = 0; i < pixels.Length; i += 64)
        {
            if (pixels[i + 2] != firstR || pixels[i + 1] != firstG || pixels[i] != firstB)
            {
                distinctFound = true;
                break;
            }
        }
        Assert.IsTrue(distinctFound, $"Screenshot {fileName} rendered as a single solid colour.");
    }

    private static string ResolveScreenshotOutputDirectory()
    {
        var env = Environment.GetEnvironmentVariable("GPUVALET_SCREENSHOTS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env!);
        }

        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GpuValet.slnx")))
            {
                return Path.Combine(dir.FullName, "artifacts", "screenshots");
            }
            dir = dir.Parent;
        }

        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "artifacts", "screenshots");
    }

    private static bool IsEffectivelyVisible(DependencyObject element, DependencyObject stopAt)
    {
        var current = element;
        while (current != null)
        {
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
            if (ReferenceEquals(current, stopAt)) break;
            current = VisualTreeHelper.GetParent(current);
        }
        return true;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var grandChild in FindVisualChildren<T>(child))
            {
                yield return grandChild;
            }
        }
    }

    private static void ConfigureOverviewFirstRun(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = false,
            OnCharger = false,
            BatteryPercent = 82,
            Watts = 14.8,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.LocalCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, new[]
        {
            new ReadinessItem(ReadinessCode.TrialNeeded, Severity.BlocksParking),
            new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice),
        }));
    }

    private static void ConfigureOverviewReady(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            OnCharger = false,
            BatteryPercent = 76,
            Watts = 14.3,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewTrackingWakes(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            TracksWakes = true,
            OnCharger = false,
            BatteryPercent = 76,
            Watts = 14.3,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewAllOpen(MainViewModel vm)
    {
        ConfigureOverviewTrackingWakes(vm);
        if (!vm.IsUpdateHelpOpen) vm.ToggleUpdateHelpCommand.Execute(null);
        if (!vm.AreDetailsOpen) vm.ToggleDetailsCommand.Execute(null);
    }

    private static void ConfigureOverviewConnectionLate(MainViewModel vm)
    {
        ConfigureOverviewDisconnected(vm);
        vm.MakeConnectionLateForPreview();
    }

    private static void ConfigureOverviewInTheWay(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, new[]
        {
            new ReadinessItem(ReadinessCode.AppsUsingGpu, Severity.BlocksParking, "PhotoEditor"),
            new ReadinessItem(ReadinessCode.DisplayOnGpu, Severity.BlocksParking, "External monitor"),
            new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice),
        }));
    }

    private static void ConfigureOverviewParkedOff(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.Off,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            OnCharger = false,
            BatteryPercent = 74,
            Watts = 6.1,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewParkedTurningOff(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.TurningOff,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            OnCharger = false,
            BatteryPercent = 73,
            Watts = 10.9,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewOriginalDriverMissing(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.Off,
            OriginalDriverMissing = true,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            OnCharger = false,
            BatteryPercent = 69,
            Watts = 6.3,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewReplaced(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Replaced,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            OnCharger = false,
            BatteryPercent = 65,
            Watts = 13.7,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewUpdateFinished(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            PausedForUpdate = true,
            UpdateFinished = true,
            OnCharger = true,
            BatteryPercent = 94,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewRestartNeeded(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.RestartNeeded,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.RestartNeeded,
            LastRefusal = Refusal.RestartNeeded,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = true,
            OnCharger = false,
            BatteryPercent = 61,
            Watts = 13.2,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
    }

    private static void ConfigureOverviewDisconnected(MainViewModel vm)
    {
        vm.ActivePage = AppPage.Overview;
        vm.ApplyDisconnectedDirect(ServiceConnectionState.Disconnected);
    }

    private static void ConfigureTrialReadiness(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = false,
            OnCharger = false,
            BatteryPercent = 80,
            Watts = 14.5,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.LocalCertificate,
        });
        vm.Trial.BeginFromScratch();
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, new[]
        {
            new ReadinessItem(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial),
            new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice),
        }));
        vm.ActivePage = AppPage.Trial;
    }

    private static void ConfigureTrialConsent(MainViewModel vm, SigningRoute route)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            TrialPassed = false,
            OnCharger = false,
            BatteryPercent = 80,
            Watts = 14.5,
            ServiceVersion = "0.1.0",
            Signing = route,
        });
        vm.Trial.BeginFromScratch();
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
        vm.Trial.GoToConsent();
        vm.ActivePage = AppPage.Trial;
    }

    private static void ConfigureTrialProgress(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Trial,
            Operation = OperationKind.Trial,
            Step = OperationStep.CallingGpu,
            SecondsLeft = 115,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            OnCharger = false,
            BatteryPercent = 77,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.LocalCertificate,
        });
        vm.ActivePage = AppPage.Trial;
    }

    private static void ConfigureTrialResult(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            OnCharger = false,
            BatteryPercent = 75,
            Watts = 14.4,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.LocalCertificate,
        });
        vm.Trial.SetResultForPreview(TrialVerdict.Works, true, 3, 0);
        vm.ActivePage = AppPage.Trial;
    }

    private static void ConfigureGpuUsers(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            ServiceVersion = "0.1.0",
        });
        vm.GpuUsers.ApplyUsers(new GpuUsers(false, new[]
        {
            new GpuUser(4100, "PhotoEditor", false),
            new GpuUser(4200, "Browser", false),
            new GpuUser(812, "dwm.exe", true),
        }));
        vm.GpuUsers.SetForceConfirmationForPreview("PhotoEditor");
        vm.ActivePage = AppPage.GpuUsers;
    }

    private static void ConfigureGpuUsersAfterRefusal(MainViewModel vm)
    {
        ConfigureGpuUsers(vm);
        vm.GpuUsers.ClearForceConfirmation();
        foreach (var user in vm.GpuUsers.Users) user.IsSelected = false;
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Failed,
            LastRefusal = Refusal.GpuInUse,
            LastFinished = new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc),
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            ServiceVersion = "0.1.0",
        });
    }

    private static readonly DateTime PreviewNowUtc = new(2026, 12, 29, 15, 0, 0, DateTimeKind.Utc);

    private static WakeReport SampleWakesReport(bool tracking, DateTime? trackingSince = null)
    {
        var noon = new DateTime(2026, 12, 29, 14, 10, 0, DateTimeKind.Utc);
        return new WakeReport
        {
            Tracking = tracking,
            TrackingSince = tracking ? trackingSince ?? noon.AddHours(-3) : null,
            Watching = tracking,
            Since = noon.AddHours(-9),
            Normal = new WakeTotals { Count = 12, SecondsWatched = 130 * 60, SecondsAwake = 1404 },
            Parked = new WakeTotals { Count = 1, SecondsWatched = 14 * 60, SecondsAwake = 17 },
            Reasons = new[]
            {
                new WakeReason(GpuMode.Normal, WakeCause.Program, "PhotoEditor", 9),
                new WakeReason(GpuMode.Normal, WakeCause.WindowsManagement, "HardwareMonitor", 3),
                new WakeReason(GpuMode.Parked, WakeCause.ParkedDriver, null, 1),
            },
            Log = new[]
            {
                new WakeEntry(noon.AddMinutes(-10), GpuMode.Parked, WakeCause.ParkedDriver, null, 13.4),
                new WakeEntry(noon.AddMinutes(-50), GpuMode.Normal, WakeCause.Program, "PhotoEditor", 15.2),
                new WakeEntry(noon.AddMinutes(-61), GpuMode.Normal, WakeCause.GpuValet, null, 13.5),
            },
        };
    }

    private static void ConfigureWakes(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.Wakes.Apply(SampleWakesReport(tracking: true));
        vm.ActivePage = AppPage.Wakes;
    }

    private static void ConfigureWakesLongRunning(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.Wakes.Apply(SampleWakesReport(tracking: true, trackingSince: PreviewNowUtc.AddDays(-10)));
        vm.ActivePage = AppPage.Wakes;
    }

    private static void ConfigureWakesOff(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.Wakes.Apply(new WakeReport { Tracking = false, Watching = false, Since = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc) });
        vm.ActivePage = AppPage.Wakes;
    }

    private static void ConfigureWakesOffWithResults(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        vm.Wakes.Apply(SampleWakesReport(tracking: false));
        vm.ActivePage = AppPage.Wakes;
    }

    private static void ConfigureWakesNotWatching(MainViewModel vm)
    {
        ConfigureOverviewReady(vm);
        var since = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        vm.Wakes.Apply(new WakeReport { Tracking = true, TrackingSince = since, Watching = false, Since = since, Normal = new WakeTotals { Count = 1, SecondsWatched = 700, SecondsAwake = 14 } });
        vm.ActivePage = AppPage.Wakes;
    }

    private static void ConfigureHelp(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.Help.ApplyDiagnostics(new Diagnostics(new[]
        {
            new KeyValuePair<string, string>("Summary", "GPU Valet 0.1.0\nGPU: NVIDIA GeForce RTX 4070 Laptop GPU\nNo personal details are included."),
            new KeyValuePair<string, string>("Service log", "2026-12-28T18:00:00Z Ready"),
        }));
        vm.ActivePage = AppPage.Help;
    }
}
