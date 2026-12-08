using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XASharp.SqlServer.Xa;

/// <summary>The format ID and two opaque identifiers of one XA branch.</summary>
public sealed class XaXid : IEquatable<XaXid>
{
    private readonly byte[] globalId;
    private readonly byte[] branchId;

    public int FormatId { get; }
    public ReadOnlySpan<byte> GlobalId => globalId;
    public ReadOnlySpan<byte> BranchId => branchId;

    public XaXid(int formatId, ReadOnlySpan<byte> globalId, ReadOnlySpan<byte> branchId)
    {
        if (formatId == -1)
            throw new ArgumentOutOfRangeException(nameof(formatId), "XA reserves -1 for the null XID.");
        if (globalId.Length is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(globalId));
        if (branchId.Length > 64)
            throw new ArgumentOutOfRangeException(nameof(branchId));

        FormatId = formatId;
        this.globalId = globalId.ToArray();
        this.branchId = branchId.ToArray();
    }

    public static XaXid Create() => new(0x53515841, RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16));

    public bool Equals(XaXid? other) => other is not null && FormatId == other.FormatId
        && GlobalId.SequenceEqual(other.GlobalId) && BranchId.SequenceEqual(other.BranchId);

    public override bool Equals(object? obj) => Equals(obj as XaXid);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FormatId);
        hash.AddBytes(GlobalId);
        hash.AddBytes(BranchId);
        return hash.ToHashCode();
    }

    public override string ToString() => $"{FormatId:X8}/{Convert.ToHexString(GlobalId)}/{Convert.ToHexString(BranchId)}";

    internal static IReadOnlyList<XaXid> DecodeRecovery(ReadOnlySpan<byte> data)
    {
        var branches = new List<XaXid>();
        while (!data.IsEmpty)
        {
            if (data.Length < 6)
                throw new InvalidDataException("Incomplete XA recovery header.");

            int format = BinaryPrimitives.ReadInt32LittleEndian(data);
            int globalLength = data[4], branchLength = data[5];
            int recordLength = 6 + globalLength + branchLength;
            if (format == -1 || globalLength is < 1 or > 64 || branchLength > 64 || data.Length < recordLength)
                throw new InvalidDataException("Invalid XA recovery record.");

            branches.Add(new(format, data.Slice(6, globalLength), data.Slice(6 + globalLength, branchLength)));
            data = data[recordLength..];
        }
        return branches;
    }
}
