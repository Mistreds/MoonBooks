using System;
using System.Collections.Generic;

namespace MoonBooks.Services;

public enum LibraryViewMode
{
    Shelves,
    Grid,
    List,
}

public enum SyncProviderKind
{
    None,
    WebDav,
    GoogleDrive,
}

public enum SyncMode
{
    ReadingStatus,
    StatusAndBooks,
}

public enum LineSpacingPreset
{
    Tight,
    Normal,
    Relaxed,
}

public enum ReaderThemeKind
{
    White,
    Sepia,
    Gray,
    Black,
    Sage,
    Ink,
}

public enum ReaderAlignment
{
    Left,
    Justify,
}

public enum AutoScrollMode { Smooth, Line, HalfScreen, Screen, Paragraph }
public enum ReadingRuler { Underline, OneLine, TwoLines, ThreeLines, FiveLines, Focus }

public sealed class ReaderSettings
{
    public double FontSize { get; set; } = 18;
    public LineSpacingPreset LineSpacing { get; set; } = LineSpacingPreset.Normal;
    public double LineSpacingFactor { get; set; } = 1.5;
    public double ParagraphSpacingFactor { get; set; } = 0.55;
    public double PageGap { get; set; } = 48;
    public double HorizontalMargin { get; set; } = 32;
    public double TapZoneWidthPercent { get; set; } = 12;
    public ReaderThemeKind Theme { get; set; } = ReaderThemeKind.Sepia;
    public ReaderThemeKind DayTheme { get; set; } = ReaderThemeKind.Sepia;
    public ReaderThemeKind NightTheme { get; set; } = ReaderThemeKind.Ink;
    public bool ReverseTapZones { get; set; }
    public ReaderAlignment Alignment { get; set; } = ReaderAlignment.Justify;
    public bool Hyphenation { get; set; }
    public bool PageAnimation { get; set; } = true;
    public bool ScrollMode { get; set; }
    public string FontFamily { get; set; } = "Times New Roman";
    public bool Bionic { get; set; }
    public bool AllowSpread { get; set; } = true;
    public double Brightness { get; set; } = 100;
    public double AutoScrollSpeed { get; set; } = 32;
    public AutoScrollMode AutoScrollMode { get; set; }
    public double Warmth { get; set; }
    public bool ShowRuler { get; set; }
    public ReadingRuler Ruler { get; set; } = ReadingRuler.OneLine;

    public double LineHeightFactor => LineSpacingFactor;

    public static double Snap(double value, double min, double max, double step)
    {
        if (step <= 0)
            return Math.Clamp(value, min, max);
        var clamped = Math.Clamp(value, min, max);
        var steps = Math.Round((clamped - min) / step, MidpointRounding.AwayFromZero);
        return Math.Clamp(Math.Round(min + steps * step, 4), min, max);
    }

    public void ApplyDefaultsAndClamp(bool lineSpacingFactorPresent)
    {
        if (!lineSpacingFactorPresent)
        {
            LineSpacingFactor = LineSpacing switch
            {
                LineSpacingPreset.Tight => 1.35,
                LineSpacingPreset.Relaxed => 1.8,
                _ => 1.55,
            };
        }

        if (Theme is ReaderThemeKind.Black or ReaderThemeKind.Ink)
            NightTheme = Theme;
        else
            DayTheme = Theme;
        FontSize = Math.Clamp(FontSize, 12, 32);
        Brightness = Math.Clamp(Brightness, 20, 100);
        AutoScrollSpeed = Math.Clamp(AutoScrollSpeed, 5, 120);
        Warmth = Math.Clamp(Warmth, 0, 100);
        if (!Enum.IsDefined(Ruler)) Ruler = ReadingRuler.OneLine;
        if (!Enum.IsDefined(AutoScrollMode)) AutoScrollMode = AutoScrollMode.Smooth;
        LineSpacingFactor = Math.Clamp(LineSpacingFactor, 1.0, 2.4);
        ParagraphSpacingFactor = Math.Clamp(ParagraphSpacingFactor, 0, 1.5);
        PageGap = Math.Clamp(PageGap <= 0 ? 48 : PageGap, 16, 120);
        HorizontalMargin = Math.Clamp(HorizontalMargin <= 0 ? 32 : HorizontalMargin, 16, 96);
        TapZoneWidthPercent = Math.Clamp(TapZoneWidthPercent <= 0 ? 12 : TapZoneWidthPercent, 5, 35);
        LineSpacing = LineSpacingFactor switch
        {
            < 1.45 => LineSpacingPreset.Tight,
            < 1.7 => LineSpacingPreset.Normal,
            _ => LineSpacingPreset.Relaxed,
        };
    }
}

public sealed class LocalBookmark
{
    public string Preview { get; set; } = string.Empty;
    public long BookId { get; set; }
    public int ChapterIndex { get; set; }
    public int CharOffset { get; set; }
    public long CreatedAtUtc { get; set; }
}

public enum HighlightColor { Gold, Mint, Rose }

public sealed class LocalNote
{
    public long BookId { get; set; }
    public int ChapterIndex { get; set; }
    public int CharOffset { get; set; }
    public string Quote { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public HighlightColor Color { get; set; }
}

public sealed class AppSettings
{
    public string LibraryPath { get; set; } = string.Empty;
    public ReaderSettings Reader { get; set; } = new();
    public long ReaderUpdatedAtUtc { get; set; }
    public string SpeechVoice { get; set; } = string.Empty;
    public int SpeechRate { get; set; }
    public LibraryViewMode ViewMode { get; set; } = LibraryViewMode.Grid;
    public SyncProviderKind SyncProvider { get; set; } = SyncProviderKind.None;
    public SyncMode SyncMode { get; set; } = SyncMode.ReadingStatus;
    public Guid DeviceId { get; set; } = Guid.NewGuid();
    public bool WatchLibrary { get; set; } = true;
    public bool AutoAcceptRemotePosition { get; set; }
    public int SyncIntervalMinutes { get; set; } = 10;
    public string MoonPlusBooksFolder { get; set; } = "Books";
    public string WebDavUrl { get; set; } = string.Empty;
    public string WebDavUser { get; set; } = string.Empty;
    public string GoogleClientId { get; set; } = string.Empty;
    public string GoogleDriveFolderId { get; set; } = string.Empty;
    public List<LocalBookmark> Bookmarks { get; set; } = [];
    public List<LocalNote> Notes { get; set; } = [];
}
