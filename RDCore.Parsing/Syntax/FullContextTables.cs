using Antlr4.Runtime.Atn;
using System.Collections.Concurrent;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// The grammar's prediction tables, for the slow parses: what one predicts with the full context is kept in them for the next one. ANTLR otherwise works it
/// out again each time, as at every blank of an indent: hundreds of megabytes for a large module.
/// </summary>
/// <remarks>
/// Tables are lent to one parse at a time, because ANTLR 4.6.6 doesn't keep these predictions safely when two threads share them: it stores a state first, and
/// marks it as one that depends on the context after, so another parse can predict from a state that isn't finished, and misread its text. There are as many
/// tables as there were ever slow parses at once.
/// </remarks>
internal static class FullContextTables
{
    // the last ones returned are lent first, so that parses that don't overlap keep adding to the same ones.
    private static readonly ConcurrentStack<ATN> Free = [];

    /// <summary>
    /// Tables that no other parse uses until the loan is disposed.
    /// </summary>
    public static Loan Lend() => new(Free.TryPop(out var tables) ? tables : new ATNDeserializer().Deserialize(VBAParser._serializedATN.ToCharArray()));

    internal sealed class Loan(ATN tables) : IDisposable
    {
        private ATN? _tables = tables;

        public ATN Tables => _tables ?? throw new ObjectDisposedException(nameof(Loan));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _tables, null) is { } returned)
            {
                Free.Push(returned);
            }
        }
    }
}
