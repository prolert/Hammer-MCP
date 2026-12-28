using System.Globalization;
using System.Text;

namespace HammerMcp.Core.Maps;

/// <summary>Structural scan only; insertion leaves every original byte of VMF text intact.</summary>
internal static class ProceduralVmf
{
    public static (int InsertAt, int MaximumId) Insertion(string text)
    {
        var scanner = new Scanner(text);
        scanner.Block(0, false);
        if (scanner.WorldCount != 1) throw new InvalidDataException("VMF must contain exactly one top-level world block.");
        return (scanner.WorldClose, scanner.MaximumId);
    }

    private sealed class Scanner(string text)
    {
        private int _position;
        public int WorldCount { get; private set; }
        public int WorldClose { get; private set; }
        public int MaximumId { get; private set; }

        public void Block(int depth, bool world)
        {
            if (depth > 128) throw new InvalidDataException("VMF nesting exceeds 128 blocks.");
            while (true)
            {
                var name = Token();
                if (name is null)
                {
                    if (depth != 0) throw new InvalidDataException("VMF contains an unclosed block.");
                    return;
                }
                if (name.Value.Value == "}" && !name.Value.Quoted)
                {
                    if (depth == 0) throw new InvalidDataException("VMF has an unexpected closing brace.");
                    if (world) WorldClose = name.Value.Start;
                    return;
                }
                if (name.Value.Value == "{" && !name.Value.Quoted) throw new InvalidDataException("VMF block name is missing.");
                var next = Token() ?? throw new InvalidDataException("VMF property or block value is missing.");
                if (next.Value == "{" && !next.Quoted)
                {
                    bool isWorld = depth == 0 && name.Value.Value == "world";
                    if (isWorld) WorldCount++;
                    Block(depth + 1, isWorld);
                }
                else
                {
                    if (next.Value == "}" && !next.Quoted || depth == 0) throw new InvalidDataException("VMF property is outside a block or missing a value.");
                    if (name.Value.Value != "id") continue;
                    if (!int.TryParse(next.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
                        throw new InvalidDataException("Existing VMF IDs must be positive 32-bit integers.");
                    MaximumId = Math.Max(MaximumId, id);
                }
            }
        }

        private (string Value, bool Quoted, int Start)? Token()
        {
            while (_position < text.Length)
            {
                if (char.IsWhiteSpace(text[_position]) || text[_position] == '\uFEFF') { _position++; continue; }
                if (_position + 1 < text.Length && text[_position] == '/' && text[_position + 1] == '/')
                {
                    while (_position < text.Length && text[_position] != '\n') _position++;
                    continue;
                }
                break;
            }
            if (_position == text.Length) return null;
            int start = _position;
            char first = text[_position++];
            if (first is '{' or '}') return (first.ToString(), false, start);
            if (first != '"')
            {
                while (_position < text.Length && !char.IsWhiteSpace(text[_position]) && text[_position] is not '{' and not '}' and not '"') _position++;
                return (text[start.._position], false, start);
            }
            var value = new StringBuilder();
            while (_position < text.Length)
            {
                char ch = text[_position++];
                if (ch == '"') return (value.ToString(), true, start);
                if (ch == '\\' && _position < text.Length && text[_position] is '"' or '\\') ch = text[_position++];
                value.Append(ch);
            }
            throw new InvalidDataException("VMF contains an unterminated quoted string.");
        }
    }
}
