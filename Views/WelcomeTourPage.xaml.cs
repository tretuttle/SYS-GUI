using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using Windows.Foundation;

namespace SysinternalsHub.Views;

// Holds the image, not the ToolInfo: a first scan finds some icons late, and the card must then compare unequal to be redrawn.
public sealed record WelcomeCard(string Title, string Description, string Glyph, string Destination, ImageSource? Icon = null)
{
    public Visibility IconVisibility => Icon is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GlyphPlateVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
}

public sealed partial class WelcomeTourPage : Page
{
    private sealed record ToolJob(string ToolId, string Title, string Description);

    private sealed record SuiteView(
        string Status,
        string ActionText,
        string? ActionGlyph,
        string ActionDestination,
        string CardsTitle,
        WelcomeCard[] Cards);

    private static readonly WelcomeCard s_monitorCard = new(
        "See what is running", "Live Monitor tracks CPU, memory, processes, and connections.", "\uE9D9", "monitor");

    private static readonly ToolJob[] s_toolJobs =
    {
        new("procexp", "Look inside a process", "Process Explorer shows the files, DLLs, and handles that a program has open."),
        new("Autoruns", "Check what starts with Windows", "Autoruns lists the programs that start by themselves and lets you turn them off."),
        new("Procmon", "Record what a program does", "Process Monitor logs each file, registry, and process event as it happens."),
        new("tcpview", "Find open connections", "TCPView shows which programs are using the network and where they connect."),
        new("sigcheck", "Check who signed a file", "Run Sigcheck here to read a file's signature and version without a terminal."),
    };

    private static readonly Dictionary<MissingSuiteReason, SuiteView> s_missingSuite = new()
    {
        [MissingSuiteReason.NotInstalled] = new(
            "The tools are not on this PC yet. SysHub does not include them, so install them from Microsoft first.",
            "See install options", null, "home",
            "Already have the tools?",
            [new("Choose your tools folder", "If the tools are already on this PC, tell SysHub which folder they are in.", "\uE8B7", "settings")]),
        [MissingSuiteReason.NotFoundWhileElevated] = new(
            "SysHub found no tools while running as administrator. In that mode it skips some folders, such as those in your user account. Start SysHub without administrator rights to search them too, or install the suite from Microsoft Store.",
            "See install options", null, "home",
            string.Empty,
            []),
        [MissingSuiteReason.CustomFolderHasNoTools] = new(
            "SysHub found no tools in the folder you chose. Pick another folder, or clear it so SysHub can look for the tools itself.",
            "Change the tools folder", "\uE8B7", "settings",
            string.Empty,
            []),
        [MissingSuiteReason.CustomFolderIgnoredWhileElevated] = new(
            "SysHub can't use your custom folder while it runs as administrator. Start SysHub without administrator rights to use the tools in it.",
            "Open Settings", "\uE713", "settings",
            string.Empty,
            []),
    };

    public WelcomeTourPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        App.Discovery.Changed += Discovery_Changed;
        Show(CurrentSuiteView());
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        base.OnNavigatedFrom(e);
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => Show(CurrentSuiteView()));

    private static SuiteView CurrentSuiteView()
    {
        var reason = MissingSuite.Classify(App.Discovery.InstallInfo, App.Settings.Current.CustomToolsDirectory);
        if (s_missingSuite.TryGetValue(reason, out var missing)) return missing;

        int count = App.Discovery.Tools.Count(tool => tool.IsInstalled);
        return new SuiteView(
            $"SysHub found {count} {(count == 1 ? "tool" : "tools")} on this PC.",
            "Browse all tools", "\uE71D", "all",
            "What do you want to do?",
            [
                s_monitorCard,
                .. from job in s_toolJobs
                   let tool = App.Discovery.FindTool(job.ToolId)
                   where tool is { IsInstalled: true }
                   select new WelcomeCard(job.Title, job.Description, tool.FallbackGlyph, $"tool:{job.ToolId}", tool.IconImageSource)
            ]);
    }

    private void Show(SuiteView view)
    {
        LiveRegion.SetText(SuiteStatusText, view.Status);

        PrimaryActionIcon.Glyph = view.ActionGlyph ?? string.Empty;
        PrimaryActionIcon.Visibility = view.ActionGlyph is null ? Visibility.Collapsed : Visibility.Visible;
        PrimaryActionText.Text = view.ActionText;
        PrimaryActionButton.Tag = view.ActionDestination;
        AutomationProperties.SetName(PrimaryActionButton, view.ActionText);

        CardsTitleText.Text = view.CardsTitle;
        CardsSection.Visibility = view.Cards.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Replacing equal cards would drop keyboard focus from the one in use.
        if (CardsRepeater.ItemsSource is not WelcomeCard[] shown || !shown.SequenceEqual(view.Cards))
        {
            CardsRepeater.ItemsSource = view.Cards;
        }
    }

    private void Destination_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string destination })
        {
            App.MainWindowInstance?.NavigateToTag(destination);
        }
    }

    private async void OpenSysinternalsDocs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenSysinternalsDocsAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Error, "Documentation did not open");
        }
        catch (Exception ex)
        {
            App.LogUiError("WelcomeTourPage.OpenSysinternalsDocs_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not open the Sysinternals documentation.", InfoBarSeverity.Error, "Documentation did not open");
        }
    }
}

internal static class LiveRegion
{
    public static void SetText(TextBlock region, string text)
    {
        if (region.Text == text) return;
        bool isFirstText = region.Text.Length == 0;
        region.Text = text;
        if (!isFirstText)
        {
            FrameworkElementAutomationPeer.FromElement(region)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }
}

// UniformGridLayout sizes every card from the first one, which cuts off a card whose text wraps to more lines.
public sealed partial class CardGridLayout : NonVirtualizingLayout
{
    public double MinColumnWidth { get; set; }
    public double Spacing { get; set; }

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        var (columns, cardWidth) = FitColumns(availableSize.Width);
        for (int i = 0; i < context.Children.Count; i++)
        {
            var card = context.Children[i];
            card.Measure(new Size(cardWidth, double.PositiveInfinity));

            // Adding or removing a card changes "3 of 8" on every card, and the repeater raises no event for the ones that stay put.
            AutomationProperties.SetPositionInSet(card, i + 1);
            AutomationProperties.SetSizeOfSet(card, context.Children.Count);
        }

        var rowHeights = context.Children.Chunk(columns).Select(RowHeight).ToList();
        return new Size(availableSize.Width, rowHeights.Sum() + Spacing * Math.Max(0, rowHeights.Count - 1));
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        var (columns, cardWidth) = FitColumns(finalSize.Width);
        double top = 0;
        foreach (var row in context.Children.Chunk(columns))
        {
            double height = RowHeight(row);
            for (int column = 0; column < row.Length; column++)
            {
                row[column].Arrange(new Rect(column * (cardWidth + Spacing), top, cardWidth, height));
            }
            top += height + Spacing;
        }
        return finalSize;
    }

    private (int Columns, double CardWidth) FitColumns(double width)
    {
        int columns = Math.Max(1, (int)((width + Spacing) / (MinColumnWidth + Spacing)));
        return (columns, (width - Spacing * (columns - 1)) / columns);
    }

    private static double RowHeight(UIElement[] row) => row.Max(card => card.DesiredSize.Height);
}
