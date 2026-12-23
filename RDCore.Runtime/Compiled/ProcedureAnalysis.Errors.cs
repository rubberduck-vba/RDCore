using RDCore.SDK.Model.Source;
using RDCore.Runtime.LanguageCore.Binding;

namespace RDCore.Runtime.Compiled;

// where an operation compiled code evaluates raises the error it finds: at the operation's expression, as the interpreter raises it.
internal sealed partial class ProcedureAnalysis
{
    private readonly List<SourceLocation> _arithmeticSites = [];

    /// <summary>
    /// Where each integral operation of the body is written, and each extended intermediate it converts, by the number compiled code knows it by: the error
    /// 6 (Overflow) or 11 (Division by zero) it raises is raised there (MS-VBAL §5.6.9.3).
    /// </summary>
    public IReadOnlyList<SourceLocation> ArithmeticSites => _arithmeticSites;

    private int ArithmeticSiteOf(BoundNode node)
    {
        _arithmeticSites.Add(node.Expression.SourceLocation);
        return _arithmeticSites.Count - 1;
    }

    private readonly HashSet<int> _leftToTheInterpreter = [];

    /// <summary>
    /// Whether compiled code raises the error the operation numbered <paramref name="site"/> finds where it finds it. It does not of one below 0, nor of an
    /// operation of an argument whose calls are made ahead of the rest of it (<see cref="ArgumentOrder.Hoists"/>): compiled code evaluates the argument whole
    /// with its calls, where MS-VBA evaluates its operations after the arguments right of it (RD-VBAL §5.3.1.11), each of which may call, or fail first. The
    /// interpreter, given the calls that were made, evaluates the rest of the statement in that order, and finds the error in its turn.
    /// </summary>
    /// <param name="site">The number of the operation (<see cref="ArithmeticSites"/>).</param>
    public bool RaisesWhereFound(int site) => site >= 0 && !_leftToTheInterpreter.Contains(site);

    // the errors of the operations numbered from first, before end, are the interpreter's to find (RaisesWhereFound).
    private void LeaveErrorsToTheInterpreter(int first, int end)
    {
        for (var site = first; site < end; site++)
        {
            _ = _leftToTheInterpreter.Add(site);
        }
    }
}
