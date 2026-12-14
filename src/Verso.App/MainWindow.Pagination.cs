using System.Windows;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Controls;

namespace Verso.App;

public partial class MainWindow
{
    private long wheelReady;
    private readonly List<(string Id, Paragraph Block)> printedBlocks = [];
    private UIElement ReadingSurface => readPrefs.Paged ? PagedView : Pages;

    private void UpdateSpreadButton()
    {
        var two = readPrefs.Paged && readPrefs.Spread;
        SpreadIcon.Data = Geometry.Parse(two
            ? "M5,1 H17 V17 H5 Z M8,6 H14 M8,10 H14"
            : "M1,2 Q6,0 11,3 Q16,0 21,2 V16 Q16,14 11,17 Q6,14 1,16 Z M11,3 V17");
        var label = UiText.Get(two ? "单页" : "双页");
        SpreadButton.ToolTip = label;
        AutomationProperties.SetName(SpreadButton, label);
    }

    private void ToggleSpread(object sender, RoutedEventArgs e)
    {
        var anchor = PageAnchor();
        readPrefs = readPrefs with { Spread = !readPrefs.Paged || !readPrefs.Spread, Paged = true, Single = false };
        configuring = true;
        FlowMode.SelectedIndex = 3;
        configuring = false;
        readTick.Stop();
        AutoTools.Visibility = Visibility.Collapsed;
        SaveReadPrefs();
        RefreshPages(anchor.Id, anchor.Ratio);
        ReadingSurface.Focus();
    }

    private void ClearPagination()
    {
        PagedView.Document = null;
        printedBlocks.Clear();
    }

    private DynamicDocumentPaginator? Paginator =>
        PagedView.Document?.DocumentPaginator as DynamicDocumentPaginator;

    private void Paginate(string? id, double ratio)
    {
        if (book == null || readChapter < 0 || readChapter >= book.Chapters.Count) return;
        var section = book.Chapters[readChapter];
        var width = PagedView.ActualWidth;
        var height = PagedView.ActualHeight;
        if (width < 1 || height < 1) return;
        var size = readPrefs.Size;
        var gap = width * .058;
        var side = readPrefs.Spread ? width * .054 : Math.Max(width * .075, (width - size * 37) / 2);
        var doc = new FlowDocument
        {
            PageWidth = width, PageHeight = height,
            PagePadding = new Thickness(side, height * .09, side, height * .075),
            ColumnGap = gap, ColumnWidth = readPrefs.Spread ? (width - 2 * side - gap) / 2 - 1 : width,
            IsColumnWidthFlexible = true, ColumnRuleWidth = readPrefs.Spread ? 1 : 0,
            FontFamily = new FontFamily("Georgia, SimSun, Microsoft YaHei UI"),
            FontSize = size, LineHeight = size * 1.68, TextAlignment = TextAlignment.Left
        };
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
        doc.SetResourceReference(FlowDocument.ColumnRuleBrushProperty, "Line");
        doc.Blocks.Add(new Paragraph(new Run(section.Title))
        {
            TextAlignment = TextAlignment.Center, FontSize = size * 1.25,
            Margin = new Thickness(0, 0, 0, size), KeepWithNext = true
        });
        printedBlocks.Clear();
        Paragraph? target = null;
        foreach (var p in section.Paragraphs)
        {
            var row = new PageLine(this, readChapter, p, false);
            var block = new Paragraph(new Run(row.Left)) { Margin = new Thickness(0, 0, 0, size * .85) };
            if (readPrefs.Layout == 0 && row.Right is { Length: > 0 } translated)
            {
                block.Inlines.Add(new LineBreak());
                block.Inlines.Add(new Run(translated));
            }
            doc.Blocks.Add(block);
            printedBlocks.Add((p.Id, block));
            if (p.Id == id) target = block;
        }
        PagedView.Document = doc;
        PagedView.UpdateLayout();
        if (Paginator is not { } paginator) return;
        if (ratio < 0)
        {
            paginator.ComputePageCount();
            PagedView.GoToPage(paginator.PageCount);
        }
        else if (target != null)
        {
            var length = target.ContentStart.GetOffsetToPosition(target.ContentEnd);
            var position = target.ContentStart.GetPositionAtOffset((int)(length * ratio)) ?? target.ContentStart;
            var number = paginator.GetPageNumber(position);
            if (number > 0) PagedView.GoToPage(number + 1);
        }
    }

    private (string? Id, double Ratio) PrintedAnchor()
    {
        if (Paginator is not { } paginator || printedBlocks.Count == 0) return (null, 0);
        var page = paginator.GetPage(Math.Max(0, PagedView.MasterPageNumber - 1));
        if (paginator.GetPagePosition(page) is TextPointer start)
        {
            foreach (var (id, block) in printedBlocks)
            {
                if (block.ContentEnd.CompareTo(start) < 0) continue;
                var length = Math.Max(1, block.ContentStart.GetOffsetToPosition(block.ContentEnd));
                return (id, Math.Clamp(block.ContentStart.GetOffsetToPosition(start) / (double)length, 0, 1));
            }
        }
        return (printedBlocks[0].Id, 0);
    }

    private void TurnPage(int step)
    {
        if (book == null || Paginator is not { } paginator) return;
        var next = PagedView.MasterPageNumber + step;
        if (next > 0 && paginator.GetPage(next - 1) != DocumentPage.Missing)
        {
            PagedView.GoToPage(next);
            return;
        }
        var chapterIndex = readChapter + step;
        if (chapterIndex < 0 || chapterIndex >= book.Chapters.Count) return;
        readChapter = chapterIndex;
        RefreshPages(null, step < 0 ? -1 : 0);
    }
}
