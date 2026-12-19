using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Zoon.Editor.Diff;

namespace Zoon.Editor.Controls;

public sealed record DiffRowModel(
    string OldLine,
    string NewLine,
    string Prefix,
    string Code,
    IBrush RowBackground,
    IBrush LeftAccent,
    Thickness AccentThickness,
    IBrush PrefixBrush,
    IBrush CodeBrush);

public sealed record SideBySideDiffRowModel(
    string LeftLineNum,
    string LeftPrefix,
    string LeftCode,
    IBrush LeftBackground,
    IBrush LeftAccent,
    IBrush LeftPrefixBrush,
    IBrush LeftCodeBrush,
    string RightLineNum,
    string RightPrefix,
    string RightCode,
    IBrush RightBackground,
    IBrush RightAccent,
    IBrush RightPrefixBrush,
    IBrush RightCodeBrush);

/// <summary>
/// Встроенный Side-by-Side (Split) и Unified Diff Viewer в строгом стиле Dark Monochrome Liquid Glass
/// (как на референсе Cline: слева Original, справа изменения агента; без кислотных цветов).
/// </summary>
public partial class MonochromeDiffViewer : UserControl
{
    private static readonly IBrush UnchangedBg = Brushes.Transparent;
    private static readonly IBrush FillerBg = SolidColorBrush.Parse("#08FFFFFF");
    private static readonly IBrush AddedBg = SolidColorBrush.Parse("#18FFFFFF");
    private static readonly IBrush RemovedBg = SolidColorBrush.Parse("#26000000");

    private static readonly IBrush AddedAccent = SolidColorBrush.Parse("#E5E5E5");
    private static readonly IBrush RemovedAccent = SolidColorBrush.Parse("#666666");

    private static readonly IBrush PrefixAdded = SolidColorBrush.Parse("#FFFFFF");
    private static readonly IBrush PrefixRemoved = SolidColorBrush.Parse("#737373");
    private static readonly IBrush PrefixNeutral = SolidColorBrush.Parse("#404040");

    private static readonly IBrush CodeAdded = SolidColorBrush.Parse("#FFFFFF");
    private static readonly IBrush CodeRemoved = SolidColorBrush.Parse("#737373");
    private static readonly IBrush CodeUnchanged = SolidColorBrush.Parse("#B8B8B8");

    private bool _isSplitMode = true;

    public bool IsSplitMode => _isSplitMode;

    public MonochromeDiffViewer()
    {
        InitializeComponent();
        SyncLayoutVisibility();
    }

    public void ShowDiff(string title, string? originalText, string? modifiedText)
    {
        DiffTitleText.Text = title;

        var diff = LineDiffEngine.Compute(originalText, modifiedText);
        AddedBadge.Text = $"+{diff.AddedCount}";
        RemovedBadge.Text = $"-{diff.RemovedCount}";

        // 1. Unified rows
        var unifiedRows = new List<DiffRowModel>(diff.Lines.Count);
        foreach (var line in diff.Lines)
        {
            var (bg, accent, thickness, prefixBrush, codeBrush) = line.Kind switch
            {
                DiffLineKind.Added => (AddedBg, AddedAccent, new Thickness(2, 0, 0, 0), PrefixAdded, CodeAdded),
                DiffLineKind.Removed => (RemovedBg, RemovedAccent, new Thickness(2, 0, 0, 0), PrefixRemoved, CodeRemoved),
                _ => (UnchangedBg, Brushes.Transparent, new Thickness(2, 0, 0, 0), PrefixNeutral, CodeUnchanged)
            };

            unifiedRows.Add(new DiffRowModel(
                line.OldLineText,
                line.NewLineText,
                line.Prefix,
                line.Text,
                bg,
                accent,
                thickness,
                prefixBrush,
                codeBrush));
        }

        // 2. Side-by-Side (Split) aligned rows (pairs contiguous Removed + Added blocks neatly side-by-side!)
        var splitRows = BuildSideBySideRows(diff.Lines);

        NoChangesText.IsVisible = diff.Lines.Count == 0;
        DiffItemsControl.ItemsSource = unifiedRows;
        SplitDiffItemsControl.ItemsSource = splitRows;
        SyncLayoutVisibility();
    }

    private static List<SideBySideDiffRowModel> BuildSideBySideRows(IReadOnlyList<DiffLine> lines)
    {
        var rows = new List<SideBySideDiffRowModel>(lines.Count);
        var i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Kind == DiffLineKind.Unchanged)
            {
                var l = lines[i];
                rows.Add(new SideBySideDiffRowModel(
                    l.OldLineText, " ", l.Text, UnchangedBg, Brushes.Transparent, PrefixNeutral, CodeUnchanged,
                    l.NewLineText, " ", l.Text, UnchangedBg, Brushes.Transparent, PrefixNeutral, CodeUnchanged));
                i++;
                continue;
            }

            var removedBlock = new List<DiffLine>();
            var addedBlock = new List<DiffLine>();

            while (i < lines.Count && lines[i].Kind == DiffLineKind.Removed)
            {
                removedBlock.Add(lines[i]);
                i++;
            }
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Added)
            {
                addedBlock.Add(lines[i]);
                i++;
            }

            var pairCount = Math.Max(removedBlock.Count, addedBlock.Count);
            for (var k = 0; k < pairCount; k++)
            {
                var hasLeft = k < removedBlock.Count;
                var hasRight = k < addedBlock.Count;

                var leftNum = hasLeft ? removedBlock[k].OldLineText : string.Empty;
                var leftPref = hasLeft ? "-" : string.Empty;
                var leftCode = hasLeft ? removedBlock[k].Text : string.Empty;
                var leftBg = hasLeft ? RemovedBg : FillerBg;
                var leftAcc = hasLeft ? RemovedAccent : Brushes.Transparent;
                var leftPrefBrush = hasLeft ? PrefixRemoved : PrefixNeutral;
                var leftCodeBrush = hasLeft ? CodeRemoved : CodeUnchanged;

                var rightNum = hasRight ? addedBlock[k].NewLineText : string.Empty;
                var rightPref = hasRight ? "+" : string.Empty;
                var rightCode = hasRight ? addedBlock[k].Text : string.Empty;
                var rightBg = hasRight ? AddedBg : FillerBg;
                var rightAcc = hasRight ? AddedAccent : Brushes.Transparent;
                var rightPrefBrush = hasRight ? PrefixAdded : PrefixNeutral;
                var rightCodeBrush = hasRight ? CodeAdded : CodeUnchanged;

                rows.Add(new SideBySideDiffRowModel(
                    leftNum, leftPref, leftCode, leftBg, leftAcc, leftPrefBrush, leftCodeBrush,
                    rightNum, rightPref, rightCode, rightBg, rightAcc, rightPrefBrush, rightCodeBrush));
            }
        }

        return rows;
    }

    private void OnToggleDiffLayoutClick(object? sender, RoutedEventArgs e)
    {
        _isSplitMode = !_isSplitMode;
        SyncLayoutVisibility();
    }

    private void SyncLayoutVisibility()
    {
        SplitSubHeader.IsVisible = _isSplitMode;
        SplitDiffScroll.IsVisible = _isSplitMode;
        DiffScroll.IsVisible = !_isSplitMode;
        LayoutToggleText.Text = _isSplitMode ? "Split" : "Unified";
    }
}
