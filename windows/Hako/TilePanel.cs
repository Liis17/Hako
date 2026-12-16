using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Hako;

/// <summary>
/// Lays visible children out as tiles in as many equal columns as fit the width, each tile going into the shortest column.
/// </summary>
public sealed class TilePanel : Panel
{
    public double MinColumnWidth { get; set; } = 320;
    public double Spacing { get; set; } = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        var (columns, width) = GetColumns(availableSize.Width);
        var heights = new double[columns];
        foreach (var child in Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            child.Measure(new Size(width, double.PositiveInfinity));
            var column = Shortest(heights);
            heights[column] += (heights[column] > 0 ? Spacing : 0) + child.DesiredSize.Height;
        }

        return new Size(double.IsInfinity(availableSize.Width) ? width * columns : availableSize.Width, heights.Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columns, width) = GetColumns(finalSize.Width);
        var heights = new double[columns];
        foreach (var child in Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            var column = Shortest(heights);
            var top = heights[column] > 0 ? heights[column] + Spacing : 0;
            child.Arrange(new Rect(column * (width + Spacing), top, width, child.DesiredSize.Height));
            heights[column] = top + child.DesiredSize.Height;
        }

        return finalSize;
    }

    private (int Columns, double Width) GetColumns(double available)
    {
        if (double.IsInfinity(available) || available <= MinColumnWidth) return (1, double.IsInfinity(available) ? MinColumnWidth : available);
        var columns = Math.Max(1, (int)((available + Spacing) / (MinColumnWidth + Spacing)));
        return (columns, (available - Spacing * (columns - 1)) / columns);
    }

    private static int Shortest(double[] heights)
    {
        var result = 0;
        for (var index = 1; index < heights.Length; index++)
            if (heights[index] < heights[result]) result = index;
        return result;
    }
}
