#if DEBUG || ENABLE_HEADLESS_CAPTURE
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using WinRT;

namespace SysinternalsHub;

public sealed partial class MainWindow
{
    private MicaController? _captureMica;
    private SystemBackdropConfiguration? _captureBackdrop;

    /// <summary>
    /// Shows this theme with the Mica of a window that is in front. A window that is recorded is never in front, and
    /// Windows gives such a window a plain color instead.
    /// </summary>
    internal void SetThemeForHeadlessCapture(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        if (_captureMica is null && MicaController.IsSupported())
        {
            _captureBackdrop = new SystemBackdropConfiguration { IsInputActive = true };
            _captureMica = new MicaController { Kind = MicaKind.BaseAlt };
            _captureMica.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        }
        if (_captureMica is not null && _captureBackdrop is not null)
        {
            _captureBackdrop.Theme = theme == ElementTheme.Light ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark;
            _captureMica.SetSystemBackdropConfiguration(_captureBackdrop);
        }
        ShowCurrentTheme();
    }
}
#endif
