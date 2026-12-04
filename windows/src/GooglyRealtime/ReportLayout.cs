namespace GooglyRealtime;

/// <summary>UI state model for the floating research report card (port of <c>ReportModel</c>).</summary>
public sealed class ReportCardState
{
    public string Question { get; private set; } = "";
    public ResearchReport? Report { get; private set; }
    public string? Error { get; private set; }
    public bool Expanded { get; private set; }
    public bool Visible { get; private set; }

    public bool IsLoading => Visible && Report is null && Error is null;

    public bool CanExpand => Report is not null || !string.IsNullOrWhiteSpace(Error);

    public string HeaderTitle =>
        Report?.Title ?? (Error is null ? "Researching" : "Research");

    public void ShowLoading(string question)
    {
        Question = question;
        Report = null;
        Error = null;
        Expanded = false;
        Visible = true;
    }

    public void ShowReport(ResearchReport report)
    {
        Question = report.Question;
        Report = report;
        Error = null;
        Visible = true;
    }

    public void ShowError(string message)
    {
        Report = null;
        Error = message;
        Expanded = false;
        Visible = true;
    }

    public bool ToggleExpanded()
    {
        if (!CanExpand) return Expanded;
        Expanded = !Expanded;
        return Expanded;
    }

    public void Close()
    {
        Visible = false;
    }
}

/// <summary>
/// Pure geometry and tool-result formatting matching <c>Mac/ReportPanel.swift</c> and
/// <c>RealtimeHost.swift</c> verbatim.
/// </summary>
public static class ReportLayout
{
    public const double CollapsedWidth = 400;
    public const double ExpandedWidth = 520;
    public const double LoadingHeight = 140;
    public const double PreviewHeight = 190;
    public const double ScreenMargin = 24;
    public const double MaxScreenHeightFraction = 0.75;

    public static Sz ComputeSize(ReportCardState state, double workAreaHeight)
    {
        var width = state.Expanded ? ExpandedWidth : CollapsedWidth;
        double height;

        if (state.Expanded && state.Report is { } report)
        {
            var lines = report.Paragraphs.Sum(p => Math.Ceiling(p.Length / 58.0));
            var content = lines * 21.0
                + report.Paragraphs.Count * 12.0
                + (report.Sources.Count == 0 ? 0.0 : 30.0 + report.Sources.Count * 22.0);
            height = Math.Min(workAreaHeight * MaxScreenHeightFraction, 110.0 + content);
            height = Math.Max(PreviewHeight, height);
        }
        else if (state.Expanded && !string.IsNullOrWhiteSpace(state.Error))
        {
            var lines = Math.Ceiling(state.Error.Length / 58.0);
            var content = lines * 21.0 + 18.0;
            height = Math.Min(workAreaHeight * MaxScreenHeightFraction, 110.0 + content);
            height = Math.Max(PreviewHeight, height);
        }
        else
        {
            height = state.CanExpand ? PreviewHeight : LoadingHeight;
        }

        return new Sz(width, height);
    }

    public static RectBox ComputeTopRightFrame(RectBox workArea, Sz cardSize) =>
        new(
            Math.Max(workArea.Left, workArea.Right - cardSize.Width - ScreenMargin),
            workArea.Top + ScreenMargin,
            cardSize.Width,
            cardSize.Height);

    public static Pt ClampOrigin(Pt origin, Sz cardSize, RectBox workArea)
    {
        var minX = workArea.Left;
        var maxX = Math.Max(minX, workArea.Right - cardSize.Width);
        var minY = workArea.Top;
        var maxY = Math.Max(minY, workArea.Bottom - cardSize.Height);
        return new Pt(Math.Clamp(origin.X, minX, maxX), Math.Clamp(origin.Y, minY, maxY));
    }

    /// <summary>Exact tool output handed back to Gemini + intercepted by the phone for transcripts.</summary>
    public static string FormatToolResult(ResearchReport report) =>
        "The full report is now in a card on the user's screen. Reply with ONE short line: the key takeaway in your own words. Don't repeat the report."
        + RealtimeSpec.ReportMarker
        + report.PlainText;
}
