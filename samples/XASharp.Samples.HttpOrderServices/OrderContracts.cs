namespace XASharp.Samples.HttpOrderServices;

public sealed record LedgerWrite(Guid OrderId, int Amount, bool Collect = false);
public sealed record LedgerReceipt(Guid OrderId, int PostedAmount);
public sealed record OrderRequest(int Amount, bool Complete, int? PostingAmount = null);
