using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Services;

/// <summary>
/// Hardware-accelerated WinUI 3 UIElement Composition spring hover and entrance animations.
/// Respects system UISettings.AnimationsEnabled.
/// </summary>
public static class CompositionHelper
{
    private static readonly ConditionalWeakTable<UIElement, object> AttachedElements = new();

    public static void AttachSpringHover(UIElement element, float hoverScale = 1.045f, float hoverLiftY = -3f)
    {
        if (AttachedElements.TryGetValue(element, out _)) return;
        AttachedElements.Add(element, new object());

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var uiSettings = new UISettings();
        bool isHovered = false;

        void UpdateCenter()
        {
            if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                element.CenterPoint = new Vector3((float)(fe.ActualWidth / 2.0), (float)(fe.ActualHeight / 2.0), 0f);
            }
        }

        void AnimateTo(float scale, float liftY, float damping = 0.55f, int periodMs = 48)
        {
            if (!uiSettings.AnimationsEnabled) return;
            UpdateCenter();

            var scaleAnim = compositor.CreateSpringVector3Animation();
            scaleAnim.Target = "Scale";
            scaleAnim.FinalValue = new Vector3(scale, scale, 1f);
            scaleAnim.DampingRatio = damping;
            scaleAnim.Period = TimeSpan.FromMilliseconds(periodMs);

            var liftAnim = compositor.CreateSpringVector3Animation();
            liftAnim.Target = "Translation";
            liftAnim.FinalValue = new Vector3(0f, liftY, 0f);
            liftAnim.DampingRatio = damping + 0.05f;
            liftAnim.Period = TimeSpan.FromMilliseconds(periodMs);

            element.StartAnimation(scaleAnim);
            element.StartAnimation(liftAnim);
        }

        void ApplyHover(bool hovered)
        {
            isHovered = hovered;
            Canvas.SetZIndex(element, hovered ? 10 : 0);
            if (hovered)
                AnimateTo(hoverScale, hoverLiftY, damping: 0.55f, periodMs: 48);
            else
                AnimateTo(1f, 0f, damping: 0.65f, periodMs: 52);
        }

        if (element is FrameworkElement frameworkElement)
        {
            frameworkElement.Loaded += (_, _) => UpdateCenter();
            frameworkElement.SizeChanged += (_, _) => UpdateCenter();
        }

        element.PointerEntered += (_, _) => ApplyHover(true);
        element.PointerExited += (_, _) => ApplyHover(false);

        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            AnimateTo(0.96f, 0f, damping: 0.7f, periodMs: 36);
        }), handledEventsToo: true);

        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (isHovered)
            {
                AnimateTo(hoverScale, hoverLiftY, damping: 0.55f, periodMs: 45);
            }
            else
            {
                AnimateTo(1f, 0f, damping: 0.65f, periodMs: 52);
            }
        }), handledEventsToo: true);
    }

    public static void PlayEntranceAnimation(UIElement element, int delayMs = 0, float offsetY = 18f)
    {
        if (!new UISettings().AnimationsEnabled) return;

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.Target = "Opacity";
        opacityAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, easing);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(300);
        opacityAnim.DelayTime = TimeSpan.FromMilliseconds(delayMs);

        var slideAnim = compositor.CreateVector3KeyFrameAnimation();
        slideAnim.Target = "Translation";
        slideAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        slideAnim.InsertKeyFrame(0f, new Vector3(0f, offsetY, 0f));
        slideAnim.InsertKeyFrame(1f, Vector3.Zero, easing);
        slideAnim.Duration = TimeSpan.FromMilliseconds(360);
        slideAnim.DelayTime = TimeSpan.FromMilliseconds(delayMs);

        element.StartAnimation(opacityAnim);
        element.StartAnimation(slideAnim);
    }
}
