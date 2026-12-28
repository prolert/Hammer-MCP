using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record ManualGroup(int Index, string Name, int Depth, int State, bool Leaf, bool OnScreen);

public sealed class ManualVisibility
{
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly ManualGroup[] _groups;
    // Keep the validated snapshot intact when callers sort or modify their returned array.
    public ManualGroup[] Groups => (ManualGroup[])_groups.Clone();
    public string Revision { get; }
    private ManualVisibility(ManualGroup[] groups, string revision) => (_groups, Revision) = (groups, revision);

    public static ManualVisibility Parse(string hex, string sceneRevision)
    {
        ArgumentNullException.ThrowIfNull(hex);
        ArgumentNullException.ThrowIfNull(sceneRevision);
        if (sceneRevision.Length == 0 || sceneRevision.Contains('\0'))
            throw new ArgumentException("Supply a nonempty scene revision without NUL.", nameof(sceneRevision));
        // Four count bytes plus at most 4096 records of five integers and 1020 UTF-16 bytes.
        if (hex.Length is < 8 or > (4 + 4096 * 1040) * 2 || hex.Length % 2 != 0) throw Malformed();
        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); }
        catch (FormatException ex) { throw new InvalidDataException("Malformed manual VisGroup hex.", ex); }
        int at = 0;
        int Read()
        {
            if (bytes.Length - at < 4) throw Malformed();
            int value = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)); at += 4;
            return value;
        }
        int count = Read();
        if (count is < 0 or > 4096) throw Malformed();
        var groups = new ManualGroup[count];
        for (int i = 0; i < count; i++)
        {
            int depth = Read(), state = Read(), leaf = Read(), onScreen = Read(), length = Read();
            if (depth is < 0 or > 64 || state is < 0 or > 15 || leaf is < 0 or > 1 || onScreen is < 0 or > 1 ||
                length is < 2 or > 1020 || length % 2 != 0 || bytes.Length - at < length ||
                (i == 0 ? depth != 0 : depth > groups[i - 1].Depth + 1)) throw Malformed();
            string name;
            try { name = Utf16.GetString(bytes, at, length); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Malformed manual VisGroup UTF-16 name.", ex); }
            at += length;
            if (name.Contains('\0')) throw Malformed();
            groups[i] = new(i, name, depth, state, leaf == 1, onScreen == 1);
        }
        if (at != bytes.Length) throw Malformed();
        for (int i = 0; i < count; i++)
        {
            bool hasChildren = i + 1 < count && groups[i + 1].Depth > groups[i].Depth;
            if (groups[i].Leaf == hasChildren) throw Malformed();
        }
        string revision;
        try { revision = Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(sceneRevision + "\n" + hex))); }
        catch (EncoderFallbackException ex) { throw new ArgumentException("Malformed scene revision UTF-16.", nameof(sceneRevision), ex); }
        return new(groups, revision);
    }

    public ManualGroup RequireLeaf(string name, string revision)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(revision);
        if (name.Length == 0 || name.Contains('\0')) throw new ArgumentException("Supply an exact manual VisGroup name without NUL.", nameof(name));
        if (!string.Equals(revision, Revision, StringComparison.Ordinal))
            throw new InvalidOperationException("Stale visibility revision. Inspect manual VisGroups again.");
        var matches = _groups.Where(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || !string.Equals(matches[0].Name, name, StringComparison.Ordinal))
            throw new InvalidOperationException("Require one exact manual VisGroup name without case-insensitive ambiguity.");
        var group = matches[0];
        if (!group.Leaf || !group.OnScreen || group.State is not (1 or 2))
            throw new InvalidOperationException("Require an on-screen leaf manual VisGroup with checkbox state 1 or 2.");
        return group;
    }

    private static InvalidDataException Malformed() => new("Malformed manual VisGroup snapshot.");
}
