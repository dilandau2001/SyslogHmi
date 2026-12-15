#nullable disable
using System.Windows;
using SyslogHmi.Models;
using SyslogHmi.Services;
using SyslogHmi.ViewModels;

namespace SyslogHmiTests.ViewModels;

public class FilterViewModelTests : DatabaseTest
{
    private readonly FilterViewModel _filter = new();

    private void Check(SyslogFacility facility, bool value = true) => _filter.FacilityOptions.Single(o => o.Tag == (int)facility).IsChecked = value;

    [Fact]
    public void SeveralFacilitiesCanBeChosen()
    {
        Assert.Equal("All", _filter.FacilitySummary);
        Check(SyslogFacility.Local0);
        Check(SyslogFacility.Mail);

        Assert.True(_filter.MatchesFilters(Trace(facility: SyslogFacility.Local0)));
        Assert.True(_filter.MatchesFilters(Trace(facility: SyslogFacility.Mail)));
        Assert.False(_filter.MatchesFilters(Trace(facility: SyslogFacility.Kernel)));
        Assert.Equal("Mail, Local0", _filter.FacilitySummary);

        _filter.SelectAllFacilitiesCommand.Execute(null);
        Assert.True(_filter.MatchesFilters(Trace(facility: SyslogFacility.Kernel)));
    }

    [Fact]
    public void TextsSeverityAndDatesFilter()
    {
        _filter.MessageFilter = "ERROR\r\nfail";
        Assert.True(_filter.MatchesFilters(Trace("it failed")));
        Assert.False(_filter.MatchesFilters(Trace("fine")));
        _filter.MessageFilter = "";
        _filter.SeverityOptions.Single(o => o.Tag == 6).IsChecked = false;
        Assert.False(_filter.MatchesFilters(Trace(severity: SyslogSeverity.Info)));
        Assert.True(_filter.MatchesFilters(Trace(severity: SyslogSeverity.Error)));

        _filter.ClearFiltersCommand.Execute(null);
        _filter.StartTime = _filter.EndTime = DateTime.Today;
        Assert.True(_filter.MatchesFilters(Trace(received: DateTime.Today.AddHours(23).AddMinutes(59).AddSeconds(30).ToUniversalTime())));
        Assert.False(_filter.MatchesFilters(Trace(received: DateTime.Today.AddDays(1).ToUniversalTime())));
        Assert.False(_filter.MatchesFilters(Trace(received: DateTime.Today.AddSeconds(-1).ToUniversalTime())));
    }

    [Fact]
    public void EndIsNeverBeforeTheStart()
    {
        _filter.StartTime = DateTime.Today;
        _filter.EndTime = DateTime.Today.AddDays(-5);
        Assert.Equal(DateTime.Today, _filter.EndTime);
    }

    [Fact]
    public void ClearingNotifiesOnce()
    {
        _filter.HostnameFilter = "x";
        var times = 0;
        _filter.FiltersChanged += (_, _) => times++;
        _filter.ClearFiltersCommand.Execute(null);
        Assert.Equal(1, times);
        Assert.Equal(1, times);
    }

    [Fact]
    public void TheQueryFindsTheSameTracesAsTheList()
    {
        const string text = "100% of it's_disk";
        var traces = new[]
        {
            Trace(text, SyslogSeverity.Error, facility: SyslogFacility.Local0), Trace("100 of it's_disk", SyslogSeverity.Error, facility: SyslogFacility.Local0),
            Trace(text, SyslogSeverity.Debug, facility: SyslogFacility.Local0), Trace(text, SyslogSeverity.Error, facility: SyslogFacility.Mail),
            Trace(text, SyslogSeverity.Error, facility: SyslogFacility.Local0, received: DateTime.UtcNow.AddDays(-9))
        };
        Database.SaveMessagesBulk(traces);
        _filter.MessageFilter = text + "\nanother";
        _filter.HostnameFilter = "web";
        _filter.SeverityOptions.Single(o => o.Tag == 7).IsChecked = false;
        Check(SyslogFacility.Local0);
        _filter.StartTime = DateTime.Today.AddDays(-1);
        _filter.EndTime = DateTime.Today.AddDays(1);

        var found = DatabaseService.ToMessages(Database.ExecuteQuery(_filter.ToSql(100), 100));

        Assert.Equal(traces.Where(_filter.MatchesFilters).Select(t => t.Id), found.Select(t => t.Id));
        Assert.Single(found);
    }

    [Fact]
    public void FiltersAreRemembered()
    {
        _filter.AppNameFilter = "ssh";
        Check(SyslogFacility.Auth);
        _filter.SeverityOptions[0].IsChecked = false;
        var again = new FilterViewModel();

        again.Load(_filter.Save());

        Assert.Equal(("ssh", "Auth", false), (again.AppNameFilter, again.FacilitySummary, again.SeverityOptions[0].IsChecked));
    }
}

public class ColorRuleViewModelTests : DatabaseTest
{
    private readonly ColorRuleViewModel _rules;
    private int _changes;

    public ColorRuleViewModelTests()
    {
        _rules = new ColorRuleViewModel(Database);
        _rules.RuleChanged += (_, _) => _changes++;
    }

    /// <summary>Adds a filter with its entry of the menu.</summary>
    private RuleFilterViewModel Filter(string name)
    {
        _rules.FormViewModel.FilterMenu.Single(f => f.Name == name).Command.Execute(null);
        return _rules.FormViewModel.Filters[^1];
    }

    private ColorRule Add(string name, string text)
    {
        _rules.NewRuleCommand.Execute(null);
        _rules.FormViewModel.RuleName = name;
        Filter("Message").Value = text;
        _rules.FormViewModel.SaveRuleCommand.Execute(null);
        return _rules.SelectedRule;
    }

    private string[] Stored() => Database.GetAllColorRules().Select(r => r.Name).ToArray();

    [Fact]
    public void NewRulePaintsTheTraces()
    {
        var form = _rules.FormViewModel;
        Assert.False(form.CanSave);
        var severities = Filter("Severity").Options;
        severities.Single(o => o.Name == "Error").IsChecked = true;
        severities.Single(o => o.Name == "Critical").IsChecked = true;
        Filter("Facility").Options.Single(o => o.Name == "Local3").IsChecked = true;
        form.SetBackgroundCommand.Execute("#B71C1C");
        form.IsBold = form.IsItalic = true;
        Assert.True(form.CanSave);
        form.SaveRuleCommand.Execute(null);

        var hit = Trace(severity: SyslogSeverity.Error, facility: SyslogFacility.Local3);
        var miss = Trace(severity: SyslogSeverity.Error, facility: SyslogFacility.Local4);
        _rules.Paint([hit, miss]);

        Assert.Equal(("#B71C1C", true, true), (hit.BackgroundColor, hit.IsBold, hit.IsItalic));
        Assert.Equal("Transparent", miss.BackgroundColor);
        Assert.Equal("Severity is Critical or Error and Facility is Local3", Stored().Single());
        Assert.Equal(1, _changes);
    }

    [Fact]
    public void HostAndApplicationCombineWithTheRest()
    {
        Filter("Hostname").Value = "web";
        var app = Filter("Application");
        (app.Comparison, app.Value) = (ComparisonType.Equals, "nginx");
        Filter("Severity").Options.Single(o => o.Name == "Error").IsChecked = true;
        _rules.FormViewModel.SaveRuleCommand.Execute(null);

        Assert.NotNull(_rules.GetApplicableRule(Trace(severity: SyslogSeverity.Error, host: "web1", app: "nginx")));
        Assert.Null(_rules.GetApplicableRule(Trace(severity: SyslogSeverity.Error, host: "db1", app: "nginx")));
        Assert.Null(_rules.GetApplicableRule(Trace(severity: SyslogSeverity.Error, host: "web1", app: "nginx2")));
        Assert.Null(_rules.GetApplicableRule(Trace(severity: SyslogSeverity.Info, host: "web1", app: "nginx")));
    }

    [Fact]
    public void SelectingARuleShowsWhatItHas()
    {
        var one = new ColorRule { Name = "one", Format = new ColorFormat("#FFFF00", "#000000", true) };
        one.Conditions.Add(new ColorCondition { PropertyName = "Severity", ComparisonValue = "4" });
        var two = new ColorRule { Name = "two", Priority = 1, Format = new ColorFormat("#FF0000", "#FFFFFF") };
        two.Conditions.Add(new ColorCondition { PropertyName = "Hostname", ComparisonType = ComparisonType.StartsWith, ComparisonValue = "db" });
        Database.SaveColorRule(one);
        Database.SaveColorRule(two);
        var rules = new ColorRuleViewModel(Database);
        var form = rules.FormViewModel;

        rules.SelectedRule = rules.ColorRules[0];
        Assert.Equal(("one", "#FFFF00", "#000000", true), (form.RuleName, form.Background, form.Foreground, form.IsBold));
        Assert.Equal("Warning", Assert.Single(Assert.Single(form.Filters).Options, o => o.IsChecked).Name);

        rules.SelectedRule = rules.ColorRules[1];
        Assert.Equal(("two", "#FF0000", "#FFFFFF", false), (form.RuleName, form.Background, form.Foreground, form.IsBold));
        var filter = Assert.Single(form.Filters);
        Assert.Equal(("Hostname", ComparisonType.StartsWith, "db"), (filter.Field.Name, filter.Comparison, filter.Value));
    }

    [Fact]
    public void SeverityAndFacilityAreAddedOnceAndTextsManyTimes()
    {
        Filter("Severity");
        Filter("Message");
        bool CanAdd(string name) => _rules.FormViewModel.FilterMenu.Single(f => f.Name == name).Command.CanExecute(null);
        Assert.False(CanAdd("Severity"));
        Assert.True(CanAdd("Facility"));
        Assert.True(CanAdd("Message"));
    }

    [Fact]
    public void EditingKeepsEveryCondition()
    {
        static IEnumerable<string> Describe(ColorRule rule) => rule.Conditions
            .Select(c => $"{c.PropertyName} {c.ComparisonType} {c.ComparisonValue} {c.CaseSensitive} {string.Join('|', c.AlternativeValues)}");

        var rule = new ColorRule { Name = "mixed", Format = new ColorFormat("Red", "White") };
        rule.Conditions.Add(new ColorCondition { PropertyName = "Facility", ComparisonValue = "4", AlternativeValues = ["10"] });
        rule.Conditions.Add(new ColorCondition { PropertyName = "Message", ComparisonType = ComparisonType.RegexMatch, ComparisonValue = "a+", CaseSensitive = true });
        rule.Conditions.Add(new ColorCondition { PropertyName = "Severity", ComparisonType = ComparisonType.LessThan, ComparisonValue = "3" });
        Database.SaveColorRule(rule);
        var rules = new ColorRuleViewModel(Database);

        rules.SelectedRule = rules.ColorRules[0];
        Assert.Equal("Edit rule", rules.FormViewModel.Title);
        Assert.Equal("Severity is under Error", rules.FormViewModel.Filters[2].FixedText); // Shown, though it cannot be changed
        rules.FormViewModel.SaveRuleCommand.Execute(null);

        Assert.Equal(Describe(rule), Describe(Assert.Single(Database.GetAllColorRules())));
    }

    [Fact]
    public void NothingChangesUntilItIsSaved()
    {
        var rule = Add("one", "x");
        _rules.FormViewModel.RuleName = "other";
        _rules.FormViewModel.CancelCommand.Execute(null);
        Assert.Equal("one", rule.Name);
        Assert.Null(_rules.SelectedRule);
    }

    [Fact]
    public void OrderCopiesSwitchAndDeletionAreStored()
    {
        var a = Add("a", "x");
        var b = Add("b", "x");
        Assert.False(_rules.MoveRuleUpCommand.CanExecute(a));
        _rules.MoveRuleUpCommand.Execute(b);
        Assert.Equal(["b", "a"], Stored());
        Assert.Same(b, _rules.GetApplicableRule(Trace("x")));

        b.IsActive = false;
        _rules.ToggleRuleCommand.Execute(b);
        Assert.False(Database.GetAllColorRules()[0].IsActive);
        Assert.Same(a, _rules.GetApplicableRule(Trace("x")));

        _rules.DuplicateRuleCommand.Execute(b);
        Assert.Equal(["b", "b (copy)", "a"], Stored());
        _rules.MoveRuleDownCommand.Execute(b);
        _rules.DeleteRuleCommand.Execute(a);
        Assert.Equal(["b (copy)", "b"], Stored());
    }

    [Fact]
    public void FormExplainsWhatIsMissing()
    {
        var form = _rules.FormViewModel;
        Assert.Contains("Add a filter", form.Problem);
        var filter = Filter("Message");
        Assert.Contains("Write the text of Message", form.Problem);
        filter.Value = "(";
        filter.Comparison = ComparisonType.RegexMatch;
        Assert.Contains("not valid", form.Problem);
        filter.Value = "ok";
        Assert.Equal("", form.Problem);
        form.SetBackgroundCommand.Execute("#12");
        Assert.Contains("colors", form.Problem);
        form.SetBackgroundCommand.Execute("#112233");
        form.SetForegroundCommand.Execute("White");
        Filter("Severity");
        Assert.Contains("at least one value in Severity", form.Problem);
        form.RemoveFilterCommand.Execute(form.Filters[^1]);
        Assert.True(form.CanSave);
    }
}

public class ColorConditionTests : DatabaseTest
{
    [Theory]
    [InlineData(ComparisonType.Contains, "ERR", false, true)]
    [InlineData(ComparisonType.Contains, "ERR", true, false)]
    [InlineData(ComparisonType.NotContains, "zzz", false, true)]
    [InlineData(ComparisonType.StartsWith, "an", false, true)]
    [InlineData(ComparisonType.EndsWith, "here", false, true)]
    [InlineData(ComparisonType.Equals, "an err here", false, true)]
    [InlineData(ComparisonType.NotEquals, "an err here", false, false)]
    [InlineData(ComparisonType.RegexMatch, "e[r]+", false, true)]
    [InlineData(ComparisonType.RegexMatch, "(", false, false)]
    public void ComparisonsOfText(ComparisonType comparison, string value, bool caseSensitive, bool expected)
    {
        var condition = new ColorCondition { PropertyName = "Message", ComparisonType = comparison, ComparisonValue = value, CaseSensitive = caseSensitive };
        Assert.Equal(expected, condition.Evaluate(Trace("an err here")));
    }

    [Fact]
    public void SlowRegexDoesNotBlockTheApplication()
    {
        var condition = new ColorCondition { PropertyName = "Message", ComparisonType = ComparisonType.RegexMatch, ComparisonValue = "^(a+)+$" };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(condition.Evaluate(Trace(new string('a', 40) + "!")));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }
}
