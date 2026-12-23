using System.Text.Json;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed partial class SceneJsonReader
{
    private SaltsporeSyntax? saltsporeSyntax;

    // Observe a legacy value's syntax without changing permissive consumption.
    // For an owner this covers direct members and every component; for Fishing
    // map evidence it covers root keys and individual non-hierarchy values.
    internal void BeginScopedSyntax()
    {
        if (observeScopedBoundary) saltsporeSyntax = new();
    }

    internal bool EndScopedSyntax()
    {
        var syntax = saltsporeSyntax;
        saltsporeSyntax = null;
        return syntax?.Complete() ?? true;
    }

    // Only a genuine children array separates GameObject proof scopes. A
    // wrong-shaped value can still hide a member of this owner.
    internal SaltsporeSyntax? SuspendSaltsporeChildren()
    {
        if (saltsporeSyntax is not { } owner || Peek() != '[') return null;
        saltsporeSyntax = null;
        return owner;
    }

    internal void ResumeSaltsporeChildren(SaltsporeSyntax? owner)
    {
        if (owner is null) return;
        saltsporeSyntax = owner;
        owner.Array();
    }

    // Project the actual consumed tokens to minimal JSON tokens. The strict
    // library reader owns the nested grammar; the legacy reader still owns
    // consumption and all semantic evidence. At most a property string awaits
    // its colon between calls, irrespective of the size of the owner.
    internal sealed class SaltsporeSyntax
    {
        private JsonReaderState state = new(new JsonReaderOptions { MaxDepth = int.MaxValue });
        private readonly byte[] pending = new byte[8];
        private int count;
        private bool valid = true;

        public void Reject() => valid = false;

        public void Punctuation(char c)
        {
            if (c != '"') Push([(byte)c]);
        }

        public void String() => Push("\"s\""u8);
        public void Array() => Push("[]"u8);

        public void Scalar(string raw)
        {
            if (!valid) return;
            var scalar = new SaltsporeScalar();
            foreach (var c in raw) scalar.Observe(c);
            Scalar(scalar);
        }

        internal void Scalar(SaltsporeScalar scalar)
        {
            if (!scalar.Complete) Reject();
            else Push("0 "u8);
        }

        private void Push(ReadOnlySpan<byte> token)
        {
            if (!valid) return;
            if (count + token.Length > pending.Length)
            {
                Reject();
                return;
            }
            token.CopyTo(pending.AsSpan(count));
            count += token.Length;
            Read(final: false);
        }

        public bool Complete()
        {
            if (valid) Read(final: true);
            return valid && count == 0;
        }

        private void Read(bool final)
        {
            try
            {
                var strict = new Utf8JsonReader(pending.AsSpan(0, count), final, state);
                while (strict.Read()) { }
                state = strict.CurrentState;
                var consumed = (int)strict.BytesConsumed;
                pending.AsSpan(consumed, count - consumed).CopyTo(pending);
                count -= consumed;
            }
            catch (JsonException)
            {
                // The specialized fact fails, not the capture or other readers.
                Reject();
            }
        }
    }

    // Validate arbitrarily long skipped scalars without buffering them or
    // narrowing the legacy skip. In particular, true"instanceId":0 is not true.
    internal struct SaltsporeScalar
    {
        private enum Mode { Start, Minus, Zero, Integer, Dot, Fraction, Exp, ExpSign, ExpDigits, Literal, Invalid }
        private Mode mode;
        private string? literal;
        private int literalIndex;

        public readonly bool Complete => mode is Mode.Zero or Mode.Integer or Mode.Fraction or Mode.ExpDigits ||
            mode == Mode.Literal && literalIndex == literal!.Length;

        public void Observe(char c)
        {
            if (mode == Mode.Start && c is 't' or 'f' or 'n')
            {
                literal = c switch { 't' => "true", 'f' => "false", _ => "null" };
                literalIndex = 1;
                mode = Mode.Literal;
                return;
            }
            if (mode == Mode.Literal)
            {
                if (literalIndex == literal!.Length || literal[literalIndex++] != c) mode = Mode.Invalid;
                return;
            }
            var digit = c is >= '0' and <= '9';
            mode = mode switch
            {
                Mode.Start when c == '-' => Mode.Minus,
                Mode.Start or Mode.Minus when c == '0' => Mode.Zero,
                Mode.Start or Mode.Minus when digit => Mode.Integer,
                Mode.Integer when digit => Mode.Integer,
                Mode.Zero or Mode.Integer when c == '.' => Mode.Dot,
                Mode.Dot or Mode.Fraction when digit => Mode.Fraction,
                Mode.Zero or Mode.Integer or Mode.Fraction when c is 'e' or 'E' => Mode.Exp,
                Mode.Exp when c is '+' or '-' => Mode.ExpSign,
                Mode.Exp or Mode.ExpSign or Mode.ExpDigits when digit => Mode.ExpDigits,
                _ => Mode.Invalid
            };
        }
    }
}
