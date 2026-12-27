namespace XASharp.SqlServer.Xa;

/// <summary>Names of the two outcome tables as schema.table. Keep them unchanged while any branch is pending:
/// recovery reads the outcome from the tables configured at the time it runs.</summary>
public sealed class XaOutcomeTables
{
    private const string DefaultRegistration = "dbo.XaBranchRegistration", DefaultCommit = "dbo.XaBranchCommit";
    internal static readonly XaOutcomeTables Default = new();
    internal string QuotedRegistration { get; }
    internal string QuotedCommit { get; }
    internal bool IsDefault => Registration == DefaultRegistration && Commit == DefaultCommit;
    public string Registration { get; }
    public string Commit { get; }

    public XaOutcomeTables(string registration = DefaultRegistration, string commit = DefaultCommit)
    {
        QuotedRegistration = TableName.Quote(registration, '[', ']');
        QuotedCommit = TableName.Quote(commit, '[', ']');
        if (string.Equals(registration, commit, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The registration and commit marker need separate tables.", nameof(commit));
        (Registration, Commit) = (registration, commit);
    }
}
