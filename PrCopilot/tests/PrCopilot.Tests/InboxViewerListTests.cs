// Licensed under the MIT License.

using System.Collections.ObjectModel;
using Terminal.Gui;

namespace PrCopilot.Tests;

public class InboxViewerListTests
{
    [Fact]
    public void HeadlessListSupportsClearingSelectionAfterReplacingRows()
    {
        using var list = new ListView();
        list.SetSource(new ObservableCollection<string> { "first", "selected" });
        list.SelectedItem = 1;
        list.SetSource(new ObservableCollection<string> { "first", "replacement" });
        list.SelectedItem = -1;

        Assert.Equal(-1, list.SelectedItem);
    }

    [Fact]
    public void HeadlessListSupportsRestoringAnArbitrarySelectionAfterReorder()
    {
        using var list = new ListView();
        list.SetSource(new ObservableCollection<string> { "first", "selected", "third" });
        list.SelectedItem = 1;
        list.SetSource(new ObservableCollection<string> { "third", "first", "selected" });
        list.SelectedItem = 2;

        Assert.Equal(2, list.SelectedItem);
    }

    [Fact]
    public void HeadlessListSupportsAnEmptyPageAfterTheSelectedRowDisappears()
    {
        using var list = new ListView();
        list.SetSource(new ObservableCollection<string> { "selected" });
        list.SelectedItem = 0;
        list.SetSource(new ObservableCollection<string>());
        list.TopItem = 0;
        list.SelectedItem = -1;

        Assert.Equal(-1, list.SelectedItem);
        Assert.Equal(0, list.TopItem);
    }
}
