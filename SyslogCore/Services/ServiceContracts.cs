using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyslogHmi.Models;

namespace SyslogHmi.Services;

public sealed record LoginRequest(string Password);

/// <param name="Limit">Most rows; 0 for what the page shows.</param>
/// <param name="Typed">Numbers and nulls as such, for the application; otherwise everything is text.</param>
public sealed record QueryRequest(string Sql, int Limit = 0, bool Typed = false);

public sealed record QueryAnswer(string[] Columns, JsonElement[][] Rows, bool Truncated);

/// <param name="Received">Traces received since the service started.</param>
/// <param name="Rules">Changes when the color rules do.</param>
/// <param name="Ports">Ports of all the inputs of its pipeline, in words.</param>
public sealed record ServiceStatus(bool Listening, string Problem, long Received, long Stored, long Size, long Rules, int Tcp, int Udp, bool LocalOnly, string Version, string Ports = "");

/// <summary>The pipeline of a service. Simple: the one of its ports, to the database and one tab.</summary>
/// <param name="Counts">Traces that went into each box since the service started, by its id.</param>
/// <param name="FilesFolder">Where the boxes that store in files write.</param>
public sealed record PipelineState(Pipeline Pipeline, bool Simple, Dictionary<string, long> Counts, string Problem, string FilesFolder);

/// <summary>A Show in tab of a service, and the number of its last trace.</summary>
/// <param name="Epoch">Changes when its numbers start again.</param>
public sealed record TabInfo(string Id, string Title, long Last, string Epoch = "");

/// <summary>The traces of a tab after a number, newest first.</summary>
public sealed record TabTraces(long Last, TraceDto[] Traces);

/// <summary>A trace as the page receives it, with the colors of its rule.</summary>
public sealed record TraceDto(long Id, DateTime Timestamp, DateTime Received, string Host, string App, int Pid, string MessageId, string Severity,
    string Facility, string Message, string Original, string Source, string Background, string Foreground, bool Bold, bool Italic)
{
    public static TraceDto From(SyslogMessage m) => new(m.Id, m.Timestamp, m.ReceivedTime, m.Hostname, m.AppName, m.ProcessId, m.MessageId,
        m.SeverityName, m.FacilityName, m.Message, m.FullMessage, m.Source, RuleDto.ToCss(m.BackgroundColor), RuleDto.ToCss(m.ForegroundColor), m.IsBold, m.IsItalic);

    public SyslogMessage ToMessage()
    {
        var message = new SyslogMessage
        {
            Id = Id, Timestamp = Timestamp, ReceivedTime = Received, Hostname = Host ?? "", AppName = App ?? "", ProcessId = Pid, MessageId = MessageId ?? "",
            Severity = Enum.TryParse<SyslogSeverity>(Severity, out var severity) ? severity : SyslogSeverity.Notice,
            Facility = Enum.TryParse<SyslogFacility>(Facility, out var facility) ? facility : default,
            Message = Message ?? "", FullMessage = Original ?? "", Source = Source ?? ""
        };
        message.Compact();
        return message;
    }
}

public sealed record ConditionDto(string Property, ComparisonType Comparison, string[] Values, bool CaseSensitive);

/// <summary>A color rule as it travels.</summary>
public sealed partial record RuleDto(int Id, string Name, bool Active, string Background, string Foreground, bool Bold, bool Italic, ConditionDto[] Conditions, string Summary = null, ConditionMatch Match = ConditionMatch.All)
{
    public static RuleDto From(ColorRule r) => new(r.Id, r.Name, r.IsActive, ToCss(r.Format.BackgroundColor, "Transparent"), ToCss(r.Format.ForegroundColor, "Black"), r.Format.IsBold, r.Format.IsItalic,
        r.Conditions.Select(c => new ConditionDto(c.PropertyName, c.ComparisonType, [c.ComparisonValue, .. c.AlternativeValues], c.CaseSensitive)).ToArray(), r.Summary, r.Match);

    /// <summary>The rule as it came, without checking it.</summary>
    public ColorRule ToStoredRule() => new()
    {
        Id = Id, Name = Name, IsActive = Active, Format = new ColorFormat(Background, Foreground, Bold, Italic),
        Match = Match, Conditions = [.. Conditions.Select(ToCondition)]
    };

    private static ColorCondition ToCondition(ConditionDto c) => new()
    {
        PropertyName = c.Property, ComparisonType = c.Comparison, ComparisonValue = c.Values[0], AlternativeValues = c.Values.Skip(1).ToList(), CaseSensitive = c.CaseSensitive
    };

    /// <summary>The rule, or why it is not valid.</summary>
    public (ColorRule Rule, string Problem) ToRule()
    {
        if (Conditions is not { Length: > 0 and <= 50 }) return (null, "Add a filter: the rule needs at least one");
        if (!Color().IsMatch(Background ?? "") || !Color().IsMatch(Foreground ?? "")) return (null, "Write the colors like #1A2B3C");
        if (!Enum.IsDefined(Match)) return (null, "There is a filter that is not valid");
        var rule = new ColorRule { Id = Id, Match = Match, IsActive = Active, Format = new ColorFormat(Background, Foreground, Bold, Italic) };
        foreach (var c in Conditions)
        {
            if (c == null || !Enum.IsDefined(c.Comparison) || typeof(SyslogMessage).GetProperty(c.Property ?? "") == null) return (null, "There is a filter that is not valid");

            // The database separates several values with |
            if (c.Values is not { Length: > 0 } || c.Values.Any(string.IsNullOrWhiteSpace) || c.Values.Skip(1).Any(v => v.Contains('|')))
                return (null, $"Write or choose a value for {RuleField.NameOf(c.Property)}");
            if (c.Comparison == ComparisonType.Between && DateRange.Parse(c.Values[0]) == null) return (null, $"Write a range of dates for {RuleField.NameOf(c.Property)}, with the start before the end");
            if (c.Comparison == ComparisonType.RegexMatch)
            {
                try { _ = new Regex(c.Values[0]); }
                catch (ArgumentException) { return (null, $"This regular expression is not valid: {c.Values[0]}"); }
            }

            rule.Conditions.Add(ToCondition(c));
        }

        rule.Name = string.IsNullOrWhiteSpace(Name) ? rule.Summary : Name.Trim();
        return (rule, null);
    }

    /// <summary>The application writes the transparency first (#AARRGGBB); the page does not use it.</summary>
    internal static string ToCss(string color, string missing = "") => string.IsNullOrEmpty(color) ? missing : color is { Length: 9 } && color[0] == '#' ? "#" + color[3..] : color;

    [GeneratedRegex("^(#[0-9a-fA-F]{6}|[a-zA-Z]{1,30})\\z")]
    private static partial Regex Color();
}
