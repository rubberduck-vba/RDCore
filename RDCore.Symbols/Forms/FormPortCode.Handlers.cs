using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;

namespace RDCore.Symbols;

// the handlers of a form's events that RDForms raises under another name: Change and Click land on Changed and SelectionChanged, BeforeUpdate and Exit on
// Validate, AfterUpdate on Changed or Validated, Enter on GotFocus. The handlers of one object that land on one RDForms event are a group. A group of one
// handler that every raise of the RDForms event stands for is renamed, with every name bound to it. Any other group keeps its procedures, under a name no
// RDForms event of the object reaches, and a handler of the RDForms event is written after the last of them, which calls each where the map's condition
// holds, in the order the legacy library raised them.
internal sealed partial class FormPortCode
{
    // the event a ListBox of MSForms whose MultiSelect is not 0 never raises (Excel): its handler never ran, and is kept, and never called.
    private const string ClickEvent = "Click";

    // what the name of a kept handler ends with: no event has an underscore in its name, so RDForms raises none to it.
    private const string KeptSuffix = "_Legacy";

    // the order the legacy libraries raise the events that land on one RDForms event: BeforeUpdate then Exit on Validate; Change, Click, then AfterUpdate on
    // Changed. An event that is not listed comes after them, in the order of the text.
    private static readonly string[] LegacyOrder = ["BeforeUpdate", "Change", "Click", "AfterUpdate", "Exit"];

    // the parameter whose True, given back by a handler, refuses the leave: the handlers after the one that set it are not called.
    private const string CancelParameter = "Cancel";

    // the index an element of a control array raises its events with, before their own arguments (RDFormsForm.Raise).
    private const string IndexParameter = "Index";
    private const string IndexType = "Integer";

    // a handler the port moves: its procedure, the object whose event it handles, how the event ports, and whether the legacy object never raises it.
    private sealed record Handler(MemberDeclarationNode Procedure, string Source, string Class, bool IsArray, bool IsForm, EventPort Port, bool IsNeverRaised);

    // what the port does to the handlers of the form: the uses of each handler's procedure, the parameter declarations it writes again, and the new name of
    // each handler it renames, by the handler's symbol.
    internal sealed class HandlerMoves
    {
        public static readonly HandlerMoves None = new();

        public Dictionary<MemberDeclarationNode, List<FormCodeUse>> Procedures { get; } = new(ReferenceEqualityComparer.Instance);

        public HashSet<ParameterDeclarationNode> Parameters { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<SemanticId, string> Renamed { get; } = [];

        public Dictionary<string, string> OldNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // the handlers the form's module moves to RDForms' events; none where its controls are not known (no designer, or a UserForm without its .frx), and the
    // port refuses each handler then.
    private HandlerMoves MovesOfHandlers()
    {
        if (!_isForm || _designer is null || _designer.IsMissingState)
        {
            return HandlerMoves.None;
        }

        var moves = new HandlerMoves();
        var handlers = _module.Syntax.Children.OfType<MemberDeclarationNode>()
            .Select(MovedHandlerOf)
            .OfType<Handler>()
            .ToList();
        foreach (var handler in handlers.Where(handler => handler.IsNeverRaised))
        {
            Keep(handler, moves);
        }

        foreach (var group in handlers.Where(handler => !handler.IsNeverRaised).GroupBy(handler => (Source: handler.Source.ToUpperInvariant(), handler.Port.RDFormsName)))
        {
            Move([.. group.OrderBy(handler => Array.IndexOf(LegacyOrder, handler.Port.LegacyName) is >= 0 and var at ? at : LegacyOrder.Length)
                .ThenBy(handler => handler.Procedure.SourceLocation.Range.Start)], moves);
        }

        return moves;
    }

    // the handler a procedure of the form's module is, where its event ports to another name with the parameters it declares: mouse and key events, whose
    // handlers take other parameters or other units, are not, and neither is a handler of the form that MSForms names UserForm_.
    private Handler? MovedHandlerOf(MemberDeclarationNode procedure)
    {
        if (procedure.MemberKind != MemberKind.Procedure || !procedure.HeaderAlternatives.IsDefaultOrEmpty)
        {
            return null;
        }

        var found = SourcesOf(procedure.Name)
            .Where(source => !(source.IsForm && _map.HandlerObjectOf(source.Name) is not null))
            .Select(source => (source, Port: _map.EventOf(source.Class, procedure.Name[(source.Name.Length + 1)..])))
            .Where(each => each.Port is { IsRenamed: true, CoordinatesInLegacyUnit: false } port && port.Parameters.All(parameter => !parameter.IsAdded))
            .ToList();
        return found is [var (source, port)]
            ? new Handler(procedure, source.Name, source.Class, source.IsArray, source.IsForm, port!, IsNeverRaised(source.Name, port!.LegacyName))
            : null;
    }

    // the objects a procedure's name may handle an event of (MS-VBAL §5.3.1.8): the form's controls, a control array once, and the form.
    private IEnumerable<(string Name, string Class, bool IsArray, bool IsForm)> SourcesOf(string procedure)
        => (_designer?.AllControls() ?? [])
            .Where(control => control.Class.Name is not null)
            .GroupBy(control => control.Name, StringComparer.OrdinalIgnoreCase)
            .Select(array => (Name: array.First().Name, Class: array.First().Class.Name!, IsArray: array.Any(control => control.Index is not null), IsForm: false))
            .Append((Name: _designer?.Class.Name ?? string.Empty, Class: _designer?.Class.Name ?? string.Empty, IsArray: false, IsForm: true))
            .Where(source => source.Name.Length > 0 && procedure.Length > source.Name.Length + 1
                && procedure.StartsWith($"{source.Name}_", StringComparison.OrdinalIgnoreCase));

    // a handler of an event the control never raises: it never ran, and the port keeps it, called by nothing.
    private bool IsNeverRaised(string control, string legacyEvent)
        => _withoutClick.Contains(control) && string.Equals(legacyEvent, ClickEvent, StringComparison.OrdinalIgnoreCase);

    // the uses of a group's handlers: renamed, or kept and called from a handler of the RDForms event. A group that cannot be moved refuses the form at each
    // of its handlers.
    private void Move(IReadOnlyList<Handler> group, HandlerMoves moves)
    {
        var first = group[0];
        var name = $"{first.Source}_{first.Port.RDFormsName}";
        var parameters = first.Port.Parameters;
        var declared = group.Select(handler => handler.Procedure.HeaderChildren.OfType<ParameterDeclarationNode>().ToList()).ToList();
        var symbols = group.Select(handler => NameOccurrences.DeclaredBy(_context, _module, handler.Procedure)).ToList();
        var single = group.Count == 1 && first.Port.When == EventCondition.Always && symbols[0] is not null;

        var movable = !IsTaken(name)
            && group.All(handler => handler.Port.Parameters.Select(Declaration).SequenceEqual(parameters.Select(Declaration)))
            && group.All(handler => single || GuardOf(handler) is not null)
            && (single || group.Select((handler, at) => symbols[at] is not null && !IsTaken(KeptNameOf(handler))).All(keeps => keeps))
            && declared.All(each => each.Count == (first.IsArray ? 1 : 0) + parameters.Count && each.All(parameter => !parameter.IsOptional && !parameter.IsParamArray))
            && !NewParameterNames(first).Contains(first.Source, StringComparer.OrdinalIgnoreCase);
        if (!movable)
        {
            foreach (var handler in group)
            {
                moves.Procedures[handler.Procedure] = [Use(handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range, handler.Procedure, handler.Procedure.Name)];
            }

            return;
        }

        for (var at = 0; at < group.Count; at++)
        {
            var handler = group[at];
            var edits = new List<FormCodeEdit>();
            var uses = new List<FormCodeUse>();
            PortParameters(handler, declared[at], edits, uses, moves);
            Rename(handler, single ? name : KeptNameOf(handler), symbols[at]!.SemanticId, edits, moves);
            if (!single && at == group.Count - 1)
            {
                var end = group.Select(each => each.Procedure.EndRange ?? each.Procedure.SourceLocation.Range).MaxBy(range => range.End).End;
                edits.Add(new(handler.Procedure.SourceLocation.Uri, new SourceRange(end, end), "", NewHandler(name, group)));
            }

            moves.Procedures[handler.Procedure] =
                [new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range, handler.Procedure.Name, edits), .. uses];
        }
    }

    // a handler of an event the legacy object never raises, kept under a name no RDForms event reaches; a name the module already has refuses the form.
    private void Keep(Handler handler, HandlerMoves moves)
    {
        var at = handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range;
        if (NameOccurrences.DeclaredBy(_context, _module, handler.Procedure) is not { } symbol || IsTaken(KeptNameOf(handler)))
        {
            moves.Procedures[handler.Procedure] = [Use(at, handler.Procedure, handler.Procedure.Name)];
            return;
        }

        var edits = new List<FormCodeEdit>();
        Rename(handler, KeptNameOf(handler), symbol.SemanticId, edits, moves);
        moves.Procedures[handler.Procedure] = [new(handler.Procedure.SourceLocation.Uri, at, handler.Procedure.Name, edits)];
    }

    // the name a kept handler takes, which no event of its object reaches.
    private static string KeptNameOf(Handler handler) => handler.Procedure.Name + KeptSuffix;

    // the handler's new name, and the one of every name bound to it.
    private static void Rename(Handler handler, string name, SemanticId symbol, List<FormCodeEdit> edits, HandlerMoves moves)
    {
        edits.Add(new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange!.Value, "", "", name));
        moves.Renamed[symbol] = name;
        moves.OldNames[handler.Procedure.Name] = name;
    }

    // the parameters a handler of the RDForms event takes, as the port writes them: the index of a control array's element first.
    private static IEnumerable<string> NewParameterNames(Handler handler)
        => (handler.IsArray ? [IndexParameter] : Array.Empty<string>()).Concat(handler.Port.Parameters.Select(parameter => parameter.Name));

    private static string Declaration(ParameterPort parameter) => $"{(parameter.ByRef ? "" : "ByVal ")}{parameter.Name} As {parameter.RDFormsType}";

    // the name is declared by the form's module, or written in it for something else: a procedure of that name would take it.
    private bool IsTaken(string name)
        => (_context.ScopeTree.TryGetScope(_module.Module, out var scope) && scope.DeclaredAs(name).Any())
            || _module.Syntax.WrittenDescendants().OfType<MemberDeclarationNode>().Any(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))
            || _module.Syntax.WrittenDescendants().OfType<SimpleNameExpressionNode>().Any(written => string.Equals(written.IdentifierName, name, StringComparison.OrdinalIgnoreCase));

    // the declarations of a handler's parameters that the map gives another type, such as MSForms' ReturnBoolean, which is Boolean, ByRef: each use of such a
    // parameter is of its value, or the handler refuses the form there.
    private void PortParameters(Handler handler, IReadOnlyList<ParameterDeclarationNode> declared, List<FormCodeEdit> edits, List<FormCodeUse> uses, HandlerMoves moves)
    {
        var offset = handler.IsArray ? 1 : 0;
        for (var index = 0; index < handler.Port.Parameters.Count; index++)
        {
            var parameter = handler.Port.Parameters[index];
            var written = declared[offset + index];
            if (!parameter.UnwrapsValue && string.Equals(parameter.LegacyType, parameter.RDFormsType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            moves.Parameters.Add(written);
            var range = written.SourceLocation.Range;
            var start = written.PassingRange?.Start is { } passing && passing.CompareTo(range.Start) < 0 ? passing : range.Start;
            edits.Add(new(written.SourceLocation.Uri, new SourceRange(start, range.End), "", "",
                $"{(parameter.ByRef ? "" : "ByVal ")}{written.Name} As {parameter.RDFormsType}"));
            if (parameter.UnwrapsValue)
            {
                uses.AddRange(handler.Procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
                    .Where(name => string.Equals(name.IdentifierName, written.Name, StringComparison.OrdinalIgnoreCase) && !IsMemberName(name) && !IsUsedAsAValue(name))
                    .Select(name => Use(name, name.IdentifierName)));
            }
        }
    }

    // a use of a parameter that reads or assigns its value, and not the object that held it: no member of it, no Set, no argument that could be given the object.
    private bool IsUsedAsAValue(SimpleNameExpressionNode name) => _parents[name] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode or NamedArgumentNode => false,
        AssignmentStatementNode assignment => assignment.Kind != AssignmentKind.Set,
        CallStatementNode or IndexExpressionNode => false,
        _ => true,
    };

    // the test that the RDForms event stands for the handler's legacy event, on the control the group is of, or the form (Me), or the element of the array
    // that raised it; an empty test for every raise, and none for a condition the port does not know.
    private string? GuardOf(Handler handler)
    {
        var target = handler.IsForm ? "Me" : handler.IsArray ? $"{handler.Source}({IndexParameter})" : handler.Source;
        string Member(string legacy) => $"{target}.{_map.MemberOf(handler.Class, legacy)?.RDFormsName ?? legacy}";
        return handler.Port.When switch
        {
            EventCondition.Always => string.Empty,
            EventCondition.ValueIsTrue => Member("Value"),
            EventCondition.ItemSelected => $"{Member("ListIndex")} <> -1",
            EventCondition.NoItemSelected => $"{Member("ListIndex")} = -1",
            EventCondition.Modified => Member("Modified"),
            _ => null,
        };
    }

    // the handler of the RDForms event, after the group's last procedure: Private, in the module's line ending, the legacy handlers called in order. One called
    // after a handler that takes Cancel is not called once Cancel is True.
    private string NewHandler(string name, IReadOnlyList<Handler> group)
    {
        var first = group[0];
        var parameters = (first.IsArray ? [$"{IndexParameter} As {IndexType}"] : Array.Empty<string>()).Concat(first.Port.Parameters.Select(Declaration));
        var arguments = string.Join(", ", NewParameterNames(first));
        var cancels = first.Port.Parameters.Any(parameter => string.Equals(parameter.Name, CancelParameter, StringComparison.OrdinalIgnoreCase));
        var lines = new List<string> { $"Private Sub {name}({string.Join(", ", parameters)})" };
        for (var at = 0; at < group.Count; at++)
        {
            var call = arguments.Length > 0 ? $"{KeptNameOf(group[at])} {arguments}" : KeptNameOf(group[at]);
            string[] tests = [.. new[] { cancels && at > 0 ? $"Not {CancelParameter}" : string.Empty, GuardOf(group[at])! }.Where(test => test.Length > 0)];
            lines.Add(tests.Length > 0 ? $"    If {string.Join(" And ", tests)} Then {call}" : $"    {call}");
        }

        lines.Add("End Sub");
        return _newLine + string.Join(_newLine, lines);
    }

    // a name bound to a handler the port renames, written in any module, and Me's member of its name in the form's module: its new name. One bound to nothing
    // that may be the form's, or a handler's old name in
    // a string or in an expression that is not analyzed, refuses the form: what it calls is not known.
    private FormCodeUse? RenamedUse(ExpressionNode node, SimpleNameExpressionNode name, ExpressionNode? receiver, HandlerMoves moves)
    {
        if (!moves.OldNames.TryGetValue(name.IdentifierName, out var newName))
        {
            return null;
        }

        if (_bindings.Value(node) is { } binding)
        {
            return moves.Renamed.TryGetValue(binding, out var renamed)
                ? new(name.SourceLocation.Uri, name.SourceLocation.Range, name.IdentifierName, [new(name.SourceLocation.Uri, name.SourceLocation.Range, "", "", renamed)])
                : null;
        }

        // Me's member of the name, in the form's module, is the handler: no other member of the form has its name.
        if (_isForm && node is MemberAccessExpressionNode && receiver is InstanceExpressionNode)
        {
            return new(name.SourceLocation.Uri, name.SourceLocation.Range, name.IdentifierName, [new(name.SourceLocation.Uri, name.SourceLocation.Range, "", "", newName)]);
        }

        return node is MemberAccessExpressionNode && !MayBeOfTheForm(receiver) ? null : Use(name, name.IdentifierName);
    }
}
