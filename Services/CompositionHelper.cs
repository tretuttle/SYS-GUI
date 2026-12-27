using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Services;

/// <summary>
/// Plays entrance animations. Does nothing when animation effects are off in Windows.
/// </summary>
public static class CompositionHelper
{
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
