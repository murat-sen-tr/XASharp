using System.Text.RegularExpressions;
using XASharp.PostgreSql;

namespace XASharp.Http;

/// <summary>Names of the participant's tables as schema.table. Keep them unchanged while any branch is pending.</summary>
public sealed partial class PostgresHttpTables
{
    internal static readonly PostgresHttpTables Default = new();
    internal string QuotedOutcome { get; }
    internal string QuotedRequest { get; }
    internal string QuotedReply { get; }
    public string Outcome { get; }
    public string Request { get; }
    public string Reply { get; }

    public PostgresHttpTables(string outcome = PostgresResource.DefaultOutcomeTable, string request = "public.xa_http_request",
        string reply = "public.xa_http_reply")
    {
        QuotedOutcome = TableName.Quote(outcome, '"', '"');
        QuotedRequest = TableName.Quote(request, '"', '"');
        QuotedReply = TableName.Quote(reply, '"', '"');
        if (outcome == request || outcome == reply || request == reply)
            throw new ArgumentException("Outcomes, requests and replies need separate tables.");
        (Outcome, Request, Reply) = (outcome, request, reply);
    }

    /// <summary>The identity that callers of a participant with these tables must configure. Default names leave it unchanged.
    /// Both sides refuse to work together after a rename, because the new tables hold no trace of earlier branches.</summary>
    public string Identify(string participant)
    {
        if (Expanded().IsMatch(participant))
            throw new ArgumentException("Supply the participant's own name, not the result of Identify.", nameof(participant));
        return (Outcome, Request, Reply) == (Default.Outcome, Default.Request, Default.Reply) ? participant : $"{participant};{Outcome},{Request},{Reply}";
    }

    [GeneratedRegex(@";[A-Za-z_]\w{0,62}\.[A-Za-z_]\w{0,62}(,[A-Za-z_]\w{0,62}\.[A-Za-z_]\w{0,62}){2}\z", RegexOptions.ECMAScript)]
    private static partial Regex Expanded();
}
