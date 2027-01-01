using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GpuValet.App.Theming;

/// <summary>
/// Provides subtle, one-shot UI transitions strictly when state changes.
/// Automatically disables all motion while a trial checks the parked GPU or when Windows animations are turned off.
/// </summary>
public static class MotionHelper
{
    private static readonly IEasingFunction EaseOut = CreateEase();

    /// <summary>Optional test hook to override SystemParameters.ClientAreaAnimation deterministically.</summary>
    internal static Func<bool>? SystemAnimationsOverride { get; set; }

    public static bool IsSystemAnimationEnabled()
    {
        if (SystemAnimationsOverride != null)
        {
            return SystemAnimationsOverride();
        }

        try
        {
            return SystemParameters.ClientAreaAnimation;
        }
        catch
        {
            return false;
        }
    }

    public static bool ShouldAnimate(bool animationsAllowedByState) =>
        animationsAllowedByState && IsSystemAnimationEnabled();

    /// <summary>Plays a subtle fade and vertical settle when a view or stage appears.</summary>
    public static void AnimateEntrance(UIElement target, TranslateTransform? slideTransform, bool animationsAllowedByState)
    {
        if (target == null) return;

        if (!ShouldAnimate(animationsAllowedByState))
        {
            StopAnimations(target, slideTransform);
            return;
        }

        var fade = new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        target.Opacity = 1.0;
        target.BeginAnimation(UIElement.OpacityProperty, fade);

        if (slideTransform != null)
        {
            var slide = new DoubleAnimation(6.0, 0.0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = EaseOut,
                FillBehavior = FillBehavior.Stop,
            };
            slideTransform.Y = 0.0;
            slideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    /// <summary>Plays a brief, subtle opacity settle when the GPU status changes.</summary>
    public static void AnimateStateChange(UIElement target, bool animationsAllowedByState)
    {
        if (target == null) return;

        if (!ShouldAnimate(animationsAllowedByState))
        {
            StopAnimations(target, null);
            return;
        }

        var settle = new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        target.Opacity = 1.0;
        target.BeginAnimation(UIElement.OpacityProperty, settle);
    }

    /// <summary>Immediately stops any active transition and snaps the element to its resting state.</summary>
    public static void StopAnimations(UIElement? target, TranslateTransform? slideTransform = null)
    {
        if (target != null)
        {
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = 1.0;
        }

        if (slideTransform != null)
        {
            slideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            slideTransform.Y = 0.0;
        }
    }

    private static IEasingFunction CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
}
