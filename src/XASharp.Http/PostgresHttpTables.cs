using XASharp.PostgreSql;

namespace XASharp.Http;

/// <summary>Names of the participant's tables as schema.table. Keep them unchanged while any branch is pending.</summary>
public sealed class PostgresHttpTables
{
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
}
