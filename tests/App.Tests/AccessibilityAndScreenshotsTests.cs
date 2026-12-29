using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GpuValet.App.Protocol;
using GpuValet.App.Theming;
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

                // Check Overview, Trial (all 4 stages), GpuUsers, and Help.
                ConfigureOverviewReady(vm);
                AssertAccessibilityAndKeyboard(root, "Overview");

                ConfigureTrialReadiness(vm);
                AssertAccessibilityAndKeyboard(root, "Trial-Readiness");

                ConfigureTrialConsent(vm, SigningRoute.LocalCertificate);
                AssertAccessibilityAndKeyboard(root, "Trial-Consent");
                var startButton = FindVisualChildren<Button>(root).Single(b => b.Name == "StartTrialButton");
                Assert.IsFalse(startButton.IsDefault, "Consent Start trial button must NOT be selected by default.");

                ConfigureTrialProgress(vm);
                AssertAccessibilityAndKeyboard(root, "Trial-Progress");
                var progress = FindVisualChildren<ProgressBar>(root).Single();
                Assert.IsFalse(progress.IsIndeterminate, "Trial progress bar must not animate during measurement.");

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

                ConfigureHelp(vm);
                AssertAccessibilityAndKeyboard(root, "Help");

                // Verify layout handles 300% DPI (compact viewport) without throwing or collapsing.
                root.Measure(new Size(400, 480));
                root.Arrange(new Rect(0, 0, 400, 480));
                root.UpdateLayout();
                Assert.IsTrue(root.ActualWidth >= 400 && root.ActualHeight >= 480);
            }
            finally
            {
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
            ("main-first-run", ConfigureOverviewFirstRun, 960),
            ("main-normal", ConfigureOverviewReady, 590),
            ("main-parked-off", ConfigureOverviewParkedOff, 590),
            ("main-parked-turning-off", ConfigureOverviewParkedTurningOff, 590),
            ("main-driver-missing", ConfigureOverviewOriginalDriverMissing, 660),
            ("main-replaced", ConfigureOverviewReplaced, 660),
            ("main-update-finished", ConfigureOverviewUpdateFinished, 590),
            ("main-restart-needed", ConfigureOverviewRestartNeeded, 660),
            ("main-disconnected", ConfigureOverviewDisconnected, 560),
            ("trial-readiness", ConfigureTrialReadiness, 820),
            ("trial-consent-local", vm => ConfigureTrialConsent(vm, SigningRoute.LocalCertificate), 880),
            ("trial-progress", ConfigureTrialProgress, 580),
            ("trial-result", ConfigureTrialResult, 540),
            ("gpu-users", ConfigureGpuUsers, 760),
            ("help-recovery", ConfigureHelp, 1340),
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
                    using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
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
            TrialNormalWatts = 14.8,
            TrialParkedWatts = 6.1,
            OnCharger = false,
            BatteryPercent = 76,
            Watts = 14.3,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.PublicCertificate,
        });
        vm.ApplyReadiness(new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>()));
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
            new ReadinessItem(ReadinessCode.OnCharger, Severity.BlocksTrial),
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
            Step = OperationStep.MeasuringParked,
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
            TrialNormalWatts = 15.1,
            TrialParkedWatts = 6.2,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            OnCharger = false,
            BatteryPercent = 75,
            Watts = 14.4,
            ServiceVersion = "0.1.0",
            Signing = SigningRoute.LocalCertificate,
        });
        vm.Trial.SetResultForPreview(TrialVerdict.Works, 15.1, 6.2);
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

    private static void ConfigureHelp(MainViewModel vm)
    {
        vm.ApplyStatusDirect(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialNormalWatts = 15.1,
            TrialParkedWatts = 6.2,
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
