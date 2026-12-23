#nullable disable
using System.Collections.Specialized;
using SyslogHmi.Models;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

public class TraceListTests : DatabaseTest
{
    private readonly FilterViewModel _filter = new();
    private readonly TraceListViewModel _list;
    private int _max = 1_000;

    public TraceListTests() => _list = new TraceListViewModel(_filter, new ColorRuleViewModel(Database), () => _max, true);

    /// <summary>Traces with these numbers, newest (highest) first.</summary>
    private static List<SyslogMessage> Numbers(int from, int count) => Enumerable.Range(from, count).Reverse().Select(i => Trace(i.ToString())).ToList();

    private static string[] Texts(IEnumerable<SyslogMessage> traces) => traces.Select(t => t.Message).ToArray();

    [Fact]
    public void TheBufferBehavesLikeAList()
    {
        var list = new TraceList();
        var expected = new List<SyslogMessage>();
        var random = new Random(7);
        for (var i = 0; i < 2_000; i++)
        {
            var some = Numbers(i * 100, random.Next(40));
            switch (random.Next(4))
            {
                case 0: list.Append(some); expected.AddRange(some); break;
                case 1 when expected.Count > 300: list.TrimTo(200); expected.RemoveRange(200, expected.Count - 200); break;
                default: list.Prepend(some); expected.InsertRange(0, some); break;
            }

            if (i % 50 == 0) Assert.Equal(expected, list);
        }

        Assert.Equal(expected, list);
        Assert.Equal(17, list.IndexOf(expected[17]));
        Assert.Equal(-1, list.IndexOf(Trace()));
        Assert.Throws<ArgumentOutOfRangeException>(() => list[list.Count]);
        list.Clear();
        Assert.Empty(list);
    }

    [Fact]
    public void LiveKeepsTheLastOnesOnTop()
    {
        _max = 5;
        _list.Add(Numbers(0, 4));
        var first = _list.Rows[0];
        _list.Add(Numbers(4, 3));
        Assert.Equal(["6", "5", "4", "3", "2"], Texts(_list.Visible));
        Assert.Equal("6", first.Trace.Message); // The same row of the grid, with the new trace
        Assert.Equal((5, 0, true), (_list.Rows.Count, _list.NewCount, _list.IsLive));
    }

    [Fact]
    public void ChoosingATraceStopsTheList()
    {
        _list.Add(Numbers(0, 10));
        _list.SelectedRow = _list.Rows[3];
        Assert.Equal(("6", true), (_list.Detail, _list.IsPaused));

        for (var i = 1; i <= 50; i++) _list.Add(Numbers(i * 10, 10));
        Assert.Equal(("6", "6", 10, 500), (_list.Detail, _list.Rows[3].Trace.Message, _list.Rows.Count, _list.NewCount));
        Assert.Equal(510, _list.All.Count); // Nothing is lost meanwhile

        var moved = 0;
        _list.Moved += (_, rows) => moved = rows;
        _list.ShowNewCommand.Execute(null);
        Assert.Equal((500, 0, "6", 503, true), (moved, _list.NewCount, _list.Detail, _list.SelectedRow.Index, _list.IsPaused));
        Assert.Equal("509", _list.Rows[0].Trace.Message);

        _list.Add(Numbers(510, 1));
        _list.ToggleLiveCommand.Execute(null);
        Assert.Equal(("510", null, "", 0), (_list.Rows[0].Trace.Message, _list.Selected, _list.Detail, _list.NewCount));
    }

    [Fact]
    public void TheChosenTraceStaysEvenIfItIsTooOld()
    {
        _max = 10;
        _list.Add(Numbers(0, 10));
        _list.SelectedRow = _list.Rows[9];
        for (var i = 1; i <= 5; i++) _list.Add(Numbers(i * 10, 10));
        Assert.Equal((10, 10, "0"), (_list.All.Count, _list.NewCount, _list.Rows[9].Trace.Message));
        _list.ShowNewCommand.Execute(null);
        Assert.Equal(("0", 19), (_list.Detail, _list.SelectedRow.Index));
        _list.IsLive = true;
        Assert.Equal(10, _list.Visible.Count);
    }

    [Fact]
    public async Task SortingPausesAndLiveRemovesTheOrder()
    {
        await WindowContext.Enter();
        _list.Add(Numbers(0, 12));
        _list.SelectedRow = _list.Rows[0];
        var asked = false;
        _list.SelectedMoved += (_, _) => asked = true;
        await _list.SortAsync("Message", false);
        Assert.Equal(["0", "1", "10", "11", "2"], Texts(_list.Visible).Take(5));
        Assert.Equal(("11", 3, true, true), (_list.Detail, _list.SelectedRow.Index, asked, _list.IsPaused));

        _list.Add(Numbers(12, 1));
        Assert.Equal((1, 12), (_list.NewCount, _list.Visible.Count));
        asked = false;
        _list.ShowNewCommand.Execute(null);
        await Wait.Until(() => asked, "the new one goes to its place");
        Assert.Equal(13, _list.Visible.Count);
        Assert.Equal("12", _list.Visible[4].Message);

        await _list.SortAsync("Severity", true);
        Assert.Equal("12", _list.Visible[0].Message); // Equal ones keep their order
        _list.IsLive = true;
        Assert.Equal(("12", "11", false), (_list.Visible[0].Message, _list.Visible[1].Message, _list.IsSorted));
        foreach (var property in new[] { "Timestamp", "ReceivedTime", "Hostname", "AppName", "ProcessId", "Facility", "Source", null }) await _list.SortAsync(property, true);
        Assert.False(_list.IsSorted);
    }

    [Fact]
    public void FiltersKeepTheChosenTrace()
    {
        _list.Add(Numbers(0, 30_000)); // Enough to be shared among processors
        Assert.Equal(1_000, _list.All.Count);
        _max = 30_000;
        _list.ReplaceAll(Numbers(0, 30_000));
        _list.Select(_list.Visible[29_995]);
        _filter.MessageFilter = "4";
        Assert.Equal(Texts(_list.All).Where(t => t.Contains('4')), Texts(_list.Visible));
        Assert.Equal(("4", _list.Visible.Count - 1), (_list.Detail, _list.SelectedRow.Index));
        _list.Add([Trace("no"), Trace("44")]);
        Assert.Equal(1, _list.NewCount);
        _filter.MessageFilter = "5";
        Assert.Equal((null, 0), (_list.Selected, _list.NewCount));
    }

    [Fact]
    public async Task OlderTracesGoToTheEnd()
    {
        await WindowContext.Enter();
        _list.ReplaceAll(Numbers(100, 10));
        _list.SelectedRow = _list.Rows[2];
        _list.AddOlder(Numbers(50, 50), false);
        _list.AddOlder(Numbers(0, 50), true);
        Assert.Equal(("107", 2, 110, "0"), (_list.Detail, _list.SelectedRow.Index, _list.Rows.Count, _list.Rows[109].Trace.Message));

        await _list.SortAsync("Message", false);
        _max = 111;
        var sorted = false;
        _list.SelectedMoved += (_, _) => sorted = true; // The last thing it does
        _list.AddOlder([Trace("00"), Trace("there is no room")], true);
        await Wait.Until(() => sorted, "it is sorted with the others");
        Assert.Equal(111, _list.Visible.Count);
        Assert.Equal("00", _list.Visible[1].Message);
        _list.Clear();
        Assert.Equal((0, true, null), (_list.Rows.Count, _list.IsLive, _list.Selected));
    }

    /// <summary>Telling the grid that everything changed is what made the window slow.</summary>
    [Fact]
    public void TheGridIsHardlyTold()
    {
        var resets = 0;
        _list.Rows.CollectionChanged += (_, e) => resets += e.Action == NotifyCollectionChangedAction.Reset ? 1 : 0;
        _list.Add(Numbers(0, 1_000));
        for (var i = 0; i < 100; i++) _list.Add(Numbers(1_000 + i * 10, 10));
        Assert.Equal((1, "1999"), (resets, _list.Rows[0].Trace.Message));

        // While it grows, the number of rows can be a little behind, until the list is paused
        _max = 5_000;
        for (var i = 0; i < 100; i++) _list.Add(Numbers(2_000 + i * 10, 10));
        Assert.InRange(resets, 2, 20);
        Assert.InRange(_list.Rows.Count, 1_880, 2_000);
        _list.IsLive = false;
        _list.Settle();
        Assert.Equal(2_000, _list.Rows.Count);
    }

    [Fact]
    public void CompactTracesSayTheSame()
    {
        var trace = new SyslogMessage { Message = "link down", FullMessage = "<11>Oct 11 host app: link down", Hostname = new string("host") };
        trace.Compact();
        trace.Compact();
        Assert.Equal("<11>Oct 11 host app: link down", trace.FullMessage);
        var other = new SyslogMessage { Message = "x", FullMessage = "nothing in common", Hostname = new string("host") };
        other.Compact();
        Assert.Equal("nothing in common", other.FullMessage);
        Assert.Same(trace.Hostname, other.Hostname);
        other.FullMessage = "another";
        Assert.Equal("another", other.FullMessage);
    }
}
