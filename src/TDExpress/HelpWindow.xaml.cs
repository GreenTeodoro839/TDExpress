using System.Windows;
using System.Windows.Controls;
using TDExpress.Core;

namespace TDExpress;

/// <summary>帮助页：几句用法，加上板上全部信号名的对照表——在 Multisim 里该用什么名字，查这里就够了。</summary>
public partial class HelpWindow : Window
{
    private sealed record Group(string Category, List<BoardPin> Pins);

    private readonly IReadOnlyList<BoardPin> _all;

    public HelpWindow(IReadOnlyList<BoardPin> pins)
    {
        InitializeComponent();
        _all = pins;
        Show(pins);
        Theme.Attach(this);
    }

    private void Show(IEnumerable<BoardPin> pins) =>
        Table.ItemsSource = pins.GroupBy(p => p.Category).Select(g => new Group(g.Key, g.ToList())).ToList();

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = FilterBox.Text.Trim();
        Show(query.Length == 0
            ? _all
            : _all.Where(p => p.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                           || p.Location.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                           || p.Note.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
    }
}
