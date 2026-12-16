using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;

namespace TeamConnect.Client;

public partial class App : System.Windows.Application
{
    private static readonly IReadOnlyDictionary<string, string> DarkPalette = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#111318", ["PanelBrush"] = "#191C23", ["PanelRaisedBrush"] = "#20242D", ["LineBrush"] = "#2B303B",
        ["TextBrush"] = "#F3F4F6", ["MutedBrush"] = "#9AA2B2", ["ButtonBackgroundBrush"] = "#252A34", ["ButtonHoverBrush"] = "#303746", ["ButtonHoverTintBrush"] = "#1AFFFFFF",
        ["TextBoxBackgroundBrush"] = "#111318", ["TextBoxBorderBrush"] = "#363D4A", ["TabSelectedBrush"] = "#222630", ["TabHoverBrush"] = "#252A34",
        ["ComboItemBrush"] = "#191C23", ["SelectionBrush"] = "#315EA8", ["HoverBorderBrush"] = "#7896C8", ["CheckBorderBrush"] = "#626C7E",
        ["TitleBarBrush"] = "#15171D", ["TreeHoverBrush"] = "#293247", ["FolderSelectionBrush"] = "#315EA8", ["InputPanelBrush"] = "#14171D",
        ["TileBorderBrush"] = "#46536B", ["TileBrush"] = "#202633", ["TileHoverBrush"] = "#273249", ["TileSelectedBrush"] = "#2A3853",
        ["TileSelectedBorderBrush"] = "#6EA0FF", ["TileIconBrush"] = "#25365A", ["TileIconForegroundBrush"] = "#8EACFF", ["StatusAvailableBrush"] = "#83D6A9",
        ["StatusUnknownBrush"] = "#9AA2B2", ["StatusReservedBrush"] = "#E6C978", ["StatusOfflineBrush"] = "#F08080", ["StatusBusyBrush"] = "#FFB86B", ["ReservationBrush"] = "#3A3322",
        ["ReservationHeaderBrush"] = "#F3D28B", ["ReservationTextBrush"] = "#F4E6C7", ["FolderAccentBrush"] = "#8FB1FF", ["FolderLocalBrush"] = "#FFCA70",
        ["FolderCountBrush"] = "#364053", ["FolderCountTextBrush"] = "#D7DEEB", ["DialogIconBrush"] = "#25365A", ["DialogIconForegroundBrush"] = "#91ABF7",
        ["DialogDetailBrush"] = "#9AA2B2", ["TagBrush"] = "#243049", ["TagBorderBrush"] = "#34446A", ["TagHoverBorderBrush"] = "#6E8FD8",
        ["TagTextBrush"] = "#AFC4FF", ["InputFieldBrush"] = "#242A36", ["InputFieldBorderBrush"] = "#505A6E"
    };

    private static readonly IReadOnlyDictionary<string, string> LightPalette = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#F3F5F8", ["PanelBrush"] = "#FFFFFF", ["PanelRaisedBrush"] = "#F7F8FA", ["LineBrush"] = "#D9DEE7",
        ["TextBrush"] = "#202633", ["MutedBrush"] = "#626D7D", ["ButtonBackgroundBrush"] = "#F0F2F6", ["ButtonHoverBrush"] = "#E4E9F1", ["ButtonHoverTintBrush"] = "#14000000",
        ["TextBoxBackgroundBrush"] = "#FFFFFF", ["TextBoxBorderBrush"] = "#C6CEDA", ["TabSelectedBrush"] = "#FFFFFF", ["TabHoverBrush"] = "#E8ECF2",
        ["ComboItemBrush"] = "#FFFFFF", ["SelectionBrush"] = "#DCE8FF", ["HoverBorderBrush"] = "#7798D0", ["CheckBorderBrush"] = "#8B96A6",
        ["TitleBarBrush"] = "#E8ECF2", ["TreeHoverBrush"] = "#E8EDF5", ["FolderSelectionBrush"] = "#DCE8FF", ["InputPanelBrush"] = "#F7F8FA",
        ["TileBorderBrush"] = "#D2D9E3", ["TileBrush"] = "#FFFFFF", ["TileHoverBrush"] = "#F4F7FC", ["TileSelectedBrush"] = "#E9F0FF",
        ["TileSelectedBorderBrush"] = "#4F7DFF", ["TileIconBrush"] = "#E5EDFF", ["TileIconForegroundBrush"] = "#4169C8", ["StatusAvailableBrush"] = "#287A4C",
        ["StatusUnknownBrush"] = "#626D7D", ["StatusReservedBrush"] = "#8A6812", ["StatusOfflineBrush"] = "#B93E48", ["StatusBusyBrush"] = "#A85B0A", ["ReservationBrush"] = "#FFF3D6",
        ["ReservationHeaderBrush"] = "#76550A", ["ReservationTextBrush"] = "#4B390E", ["FolderAccentBrush"] = "#365FAF", ["FolderLocalBrush"] = "#93620B",
        ["FolderCountBrush"] = "#E9EDF3", ["FolderCountTextBrush"] = "#465164", ["DialogIconBrush"] = "#E5EDFF", ["DialogIconForegroundBrush"] = "#4169C8",
        ["DialogDetailBrush"] = "#626D7D", ["TagBrush"] = "#EDF2FF", ["TagBorderBrush"] = "#CCD9F6", ["TagHoverBorderBrush"] = "#7798D0",
        ["TagTextBrush"] = "#3A5DB5", ["InputFieldBrush"] = "#FFFFFF", ["InputFieldBorderBrush"] = "#A9B4C4"
    };

    protected override void OnStartup(StartupEventArgs e)
    {
        ThemeSetting = Services.AppSettingsStore.Load().Theme;
        ApplyWindowsTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        base.OnExit(e);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(ApplyWindowsTheme);

    /// <summary>The teamconnect:// link this process was started with, opened once the main window has loaded.</summary>
    internal static string? PendingLaunchLink { get; set; }

    /// <summary>True while the light palette is applied.</summary>
    internal static bool IsLightTheme { get; private set; }

    /// <summary>The user's choice: follow Windows, light or dark.</summary>
    internal static Services.ThemePreference ThemeSetting { get; private set; }

    /// <summary>Raised on the UI thread after the palette was switched (or the preference changed).</summary>
    internal static event Action? ThemeChanged;

    /// <summary>Saves the preference and applies it to all windows right away.</summary>
    internal static void SetThemePreference(Services.ThemePreference preference)
    {
        ThemeSetting = preference;
        var settings = Services.AppSettingsStore.Load();
        settings.Theme = preference;
        Services.AppSettingsStore.Save(settings);
        ((App)Current).ApplyWindowsTheme();
    }

    private void ApplyWindowsTheme()
    {
        var useLightTheme = false;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        if (Environment.GetEnvironmentVariable("TEAMCONNECT_THEME") is { } forcedTheme && forcedTheme.Trim().ToLowerInvariant() is "light" or "dark")
            useLightTheme = forcedTheme.Trim().Equals("light", StringComparison.OrdinalIgnoreCase);
        else if (ThemeSetting != Services.ThemePreference.System)
            useLightTheme = ThemeSetting == Services.ThemePreference.Light;
        else if (key?.GetValue("AppsUseLightTheme") is int setting)
            useLightTheme = setting != 0;

        IsLightTheme = useLightTheme;
        ApplyPalette(useLightTheme);
        ThemeChanged?.Invoke();
    }

    private void ApplyPalette(bool useLightTheme)
    {
        var palette = useLightTheme ? LightPalette : DarkPalette;
        foreach (var (resourceKey, colorValue) in palette)
        {
            var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorValue));
            brush.Freeze();
            Resources[resourceKey] = brush;
        }
    }
}
