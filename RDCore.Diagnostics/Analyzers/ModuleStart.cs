using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace;

namespace RDCore.Diagnostics.Analyzers;

// the line a module's code starts on in its file, which a finding of the module as a whole is reported on: the top of the file for the file's own module,
// and the line after its header for a block's, which is where the parse puts the block's tree (RD-VBAL §5.1).
internal static class ModuleStart
{
    public static int LineOf(ModuleAnalysisContext context)
        => RDCoreDocument.FileOf(context.Document) != context.Document && context.ParseResult.SyntaxTree is { } module
            ? module.SourceLocation.Range.Start.Line
            : 0;

    // the module's first line, whole: the range ends where the line does, or where the module's text does when that is sooner, so that it never ends past
    // the last line of the document (an empty document has the one line, and nothing of it).
    public static SourceRange RangeOf(ModuleAnalysisContext context)
    {
        var line = LineOf(context);
        var end = new SourcePosition(line + 1, 0);
        if (context.ParseResult.SyntaxTree is { } module && module.SourceLocation.Range.End.CompareTo(end) < 0)
        {
            end = module.SourceLocation.Range.End;
        }

        return new SourceRange(new SourcePosition(line, 0), end);
    }
}
