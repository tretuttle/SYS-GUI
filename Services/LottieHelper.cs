using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Lottie;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Services;

public static class LottieHelper
{
    public static async Task LoadAsync(AnimatedVisualPlayer player, string fileName, bool looped = false)
    {
        try
        {
            var jsonPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Animations", fileName);
            if (!File.Exists(jsonPath)) return;

            var file = await StorageFile.GetFileFromPathAsync(jsonPath);
            var source = new LottieVisualSource();
            await source.SetSourceAsync(file);

            if (!player.IsLoaded) return;
            player.Source = source;
            if (new UISettings().AnimationsEnabled)
            {
                _ = player.PlayAsync(0, 1, looped: looped);
            }
            else
            {
                player.SetProgress(0);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"LottieHelper.LoadAsync('{fileName}') failed: {ex}");
        }
    }
}
