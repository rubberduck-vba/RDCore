using RDCore.Forms.Libraries;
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
// holds, in the order the legacy library raised them. A group that cannot move stays whole, as it is written, and each of its handlers has a warning, as a
// handler of an event that RDForms raises with other parameters, or in another unit, has.
internal sealed partial class FormPortCode
{
    // what the name of a kept handler ends with: no event has an underscore in its name, so RDForms raises none to it.
    private const string KeptSuffix = "_Legacy";

    // the parameter whose True, given back by a handler, refuses the leave: the handlers after the one that set it are not called.
    private const string CancelParameter = "Cancel";

    // the index an element of a control array raises its events with, before their own arguments (RDFormsForm.Raise).
    private const string IndexParameter = "Index";
    private const string IndexType = "Integer";

    // the events of a UserForm that its designer adds to the ones its class declares in MSForms.
    private static readonly HashSet<string> DesignerEvents
        = new(StringComparer.OrdinalIgnoreCase) { "Initialize", "Terminate", "Activate", "Deactivate", "Resize", "QueryClose" };

    // a handler the port moves: its procedure, the object whose event it handles, how the event ports, and whether the legacy object never raises it.
    private sealed record Handler(MemberDeclarationNode Procedure, string Source, string Class, bool IsArray, bool IsForm, EventPort Port, bool IsNeverRaised);

    // what the port does to the handlers of the form: the use of each handler's procedure, the parameter declarations that use speaks for, and the new name of
    // each handler it renames, by the handler's symbol.
    internal sealed class HandlerMoves
    {
        public static readonly HandlerMoves None = new();

        public Dictionary<MemberDeclarationNode, FormCodeUse> Procedures { get; } = new(ReferenceEqualityComparer.Instance);

        public HashSet<ParameterDeclarationNode> Parameters { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<SemanticId, string> Renamed { get; } = [];

        public Dictionary<string, string> OldNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // what becomes of the handlers of the form's module. Those of controls that are not known, a UserForm's without its .frx, are not known either: what the
    // port says of the missing file stands for them.
    private HandlerMoves MovesOfHandlers()
    {
        var moves = new HandlerMoves();
        var procedures = _module.Syntax.Children.OfType<MemberDeclarationNode>().Where(procedure => procedure.MemberKind == MemberKind.Procedure).ToList();
        foreach (var procedure in procedures)
        {
            if (WarningOfHandler(procedure) is { } warning)
            {
                Stay(procedure, warning, moves);
            }
            else if (WarningOfANewHandler(procedure) is { } runs)
            {
                // it was no handler: the types of its parameters are written again as any other procedure's.
                moves.Procedures[procedure]
                    = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [], runs);
            }
        }

        var handlers = procedures.Select(MovedHandlerOf).OfType<Handler>().ToList();
        foreach (var handler in handlers.Where(handler => handler.IsNeverRaised))
        {
            Keep(handler, moves);
        }

        foreach (var group in handlers.Where(handler => !handler.IsNeverRaised).GroupBy(handler => (Source: handler.Source.ToUpperInvariant(), handler.Port.RDFormsName)))
        {
            Move([.. group.OrderBy(handler => handler.Port.LegacyOrder).ThenBy(handler => handler.Procedure.SourceLocation.Range.Start)], moves);
        }

        return moves;
    }

    // the handler a procedure of the form's module is, where its event ports to another name with the parameters it declares: mouse and key events, whose
    // handlers take other parameters or other units, are not, and neither is a handler of the form that MSForms names UserForm_.
    private Handler? MovedHandlerOf(MemberDeclarationNode procedure)
    {
        if (!procedure.HeaderAlternatives.IsDefaultOrEmpty)
        {
            return null;
        }

        var found = SourcesOf(procedure.Name)
            .Where(source => !(source.IsForm && _map.HandlerObjectOf(source.Name) is not null))
            .Select(source => (source, Port: _map.EventOf(source.Class, procedure.Name[(source.Name.Length + 1)..])))
            .Where(each => each.Port is { IsRenamed: true })
            .ToList();
        return found is [var (source, port)]
            ? new Handler(procedure, source.Name, source.Class, source.IsArray, source.IsForm, port!, IsNeverRaised(source.Name, port!))
            : null;
    }

    // what RDForms does with a handler the port does not move: a UserForm's own, one whose header is split across the branches of an #If, and one of an event
    // that keeps its name and takes other parameters or gives them in another unit; none for any other procedure.
    private FormCodeWarning? WarningOfHandler(MemberDeclarationNode procedure)
    {
        foreach (var source in SourcesOf(procedure.Name))
        {
            var raised = procedure.Name[(source.Name.Length + 1)..];
            var handled = _map.EventOf(source.Class, raised);
            if (source.IsForm)
            {
                if (_map.HandlerObjectOf(source.Name) is { } form && WarningOfTheFormsHandler(form, raised, handled) is { } own)
                {
                    return own;
                }
            }
            else if (handled is not null
                && (ParametersOf(_map.Library, source.Class, raised) ?? ParametersOf(_map.Library, FormsPortMap.ExtenderClass, raised)) is not null
                && WarningOfAControlsHandler(procedure, source, handled) is { } warning)
            {
                return warning;
            }
        }

        return null;
    }

    // the handlers of an RDForms form's events are Form_'s, with the parameters VB6 gives them; the handler keeps its own names for those.
    private FormCodeWarning? WarningOfTheFormsHandler(string form, string raised, EventPort? handled)
    {
        if (!DesignerEvents.Contains(raised) && ParametersOf(_map.Library, FormClass, raised) is null)
        {
            return null;
        }

        var name = handled?.RDFormsName ?? raised;
        var isOfTheClass = name.Equals("Initialize", StringComparison.OrdinalIgnoreCase) || name.Equals("Terminate", StringComparison.OrdinalIgnoreCase);
        return isOfTheClass || ParametersOf(RDFormsLibraries.VB, form, name) is not null
            ? WithCoordinates(handled, new(FormCodeEffect.NeverRuns, "HandlerOfTheForm",
                HeaderOf($"{form}_{name}", isArray: false, (handled?.Parameters ?? []).Take(ParametersOf(RDFormsLibraries.VB, form, name) ?? 0))))
            : new(FormCodeEffect.NeverRuns, "HandlerNoEvent", $"{FormClass}_{raised}");
    }

    private FormCodeWarning? WarningOfAControlsHandler(
        MemberDeclarationNode procedure, (string Name, string Class, bool IsArray, bool IsForm) source, EventPort handled)
    {
        var name = $"{source.Name}_{handled.RDFormsName}";
        if (handled.IsRenamed)
        {
            return procedure.HeaderAlternatives.IsDefaultOrEmpty ? null : new(EffectOfStaying(source.Class, handled), "HandlerNotMoved", name);
        }

        // a VB6 form's code expects X and Y in twips, as RDForms gives them.
        if (_map.LegacyUnit == LegacyUnit.Twips && !handled.Parameters.Any(parameter => parameter.IsAdded))
        {
            return null;
        }

        if (ModelOf(source.Class) is { } model && model.Event(handled.RDFormsName) is null)
        {
            return new(FormCodeEffect.NeverRuns, "HandlerNoEvent", procedure.Name);
        }

        return handled.Parameters.Any(IsWrittenAgain)
            ? WithCoordinates(handled, new(FormCodeEffect.Fails, "HandlerParameters", HeaderOf(name, source.IsArray, handled.Parameters)))
            : handled.CoordinatesInLegacyUnit ? new(FormCodeEffect.AnotherResult, "HandlerCoordinates")
            : null;
    }

    // a handler that is written again as the warning says gets X and Y in another unit too, where the event has them.
    private static FormCodeWarning WithCoordinates(EventPort? handled, FormCodeWarning warning)
        => handled is { CoordinatesInLegacyUnit: true } ? warning with { Also = "HandlerCoordinates" } : warning;

    // the number of parameters of an event, as the class of a library declares it; none where it does not.
    private static int? ParametersOf(string library, string ofClass, string raised)
        => RDFormsLibraries.Instance.TryGet(library, out var description)
            ? description.Classes.FirstOrDefault(declared => string.Equals(declared.Name, ofClass, StringComparison.OrdinalIgnoreCase))
                ?.Events.FirstOrDefault(declared => string.Equals(declared.Name, raised, StringComparison.OrdinalIgnoreCase))?.Parameters.Length
            : null;

    // a handler that keeps its name runs where RDForms raises an event of that name, which is not the one it handled.
    private FormCodeEffect EffectOfStaying(string ofClass, EventPort handled)
        => ModelOf(ofClass)?.Event(handled.LegacyName) is null ? FormCodeEffect.NeverRuns : FormCodeEffect.AnotherResult;

    // a procedure that stays as it is written, its header too: what its warning says stands for the types of its parameters.
    private static void Stay(MemberDeclarationNode procedure, FormCodeWarning warning, HandlerMoves moves)
    {
        moves.Procedures[procedure]
            = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [], warning);
        moves.Parameters.UnionWith(procedure.HeaderChildren.OfType<ParameterDeclarationNode>());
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

    // a handler of an event the control never raises, by the map (a ListBox of MSForms whose MultiSelect is not 0 raises no Click): it never ran, and the
    // port keeps it, called by nothing.
    private bool IsNeverRaised(string control, EventPort port) => _suppresses(control, port.NeverRaisedWhen);

    // the uses of a group's handlers: renamed, or kept and called from a handler of the RDForms event. A group that cannot be moved stays, each of its
    // handlers with a warning.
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
        var values = movable ? group.Select((handler, at) => ValueEdits(handler, declared[at])).ToList() : [];
        if (!movable || values.Contains(null))
        {
            foreach (var handler in group)
            {
                Stay(handler.Procedure, new(EffectOfStaying(handler.Class, handler.Port), IsTaken(name) ? "HandlerNameTaken" : "HandlerNotMoved", name), moves);
            }

            return;
        }

        for (var at = 0; at < group.Count; at++)
        {
            var handler = group[at];
            var edits = values[at]!;
            PortParameters(handler, declared[at], edits, moves);
            Rename(handler, single ? name : KeptNameOf(handler), symbols[at]!.SemanticId, edits, moves);
            if (!single && at == group.Count - 1)
            {
                var end = group.Select(each => each.Procedure.EndRange ?? each.Procedure.SourceLocation.Range).MaxBy(range => range.End).End;
                edits.Add(new(handler.Procedure.SourceLocation.Uri, new SourceRange(end, end), "", NewHandler(name, group)));
            }

            moves.Procedures[handler.Procedure] =
                new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range, handler.Procedure.Name, edits);
        }
    }

    // a handler of an event the legacy object never raises, kept under a name no RDForms event reaches. Where the module already has that name it stays, and
    // runs if RDForms raises the event.
    private void Keep(Handler handler, HandlerMoves moves)
    {
        if (NameOccurrences.DeclaredBy(_context, _module, handler.Procedure) is not { } symbol || IsTaken(KeptNameOf(handler)))
        {
            if (EffectOfStaying(handler.Class, handler.Port) == FormCodeEffect.AnotherResult)
            {
                Stay(handler.Procedure, new(FormCodeEffect.AnotherResult, "HandlerNeverRan", handler.Procedure.Name), moves);
            }

            return;
        }

        var edits = new List<FormCodeEdit>();
        Rename(handler, KeptNameOf(handler), symbol.SemanticId, edits, moves);
        moves.Procedures[handler.Procedure] =
            new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range, handler.Procedure.Name, edits);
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

    // the RDForms handler gives the parameter another type than the legacy one, or adds it.
    private static bool IsWrittenAgain(ParameterPort parameter)
        => parameter.UnwrapsValue || !string.Equals(parameter.LegacyType, parameter.RDFormsType, StringComparison.OrdinalIgnoreCase);

    // the uses of a handler's parameters that held their value in an object and are that value in RDForms, as MSForms' ReturnBoolean is a Boolean: what names
    // the value names the parameter. None can move where the code uses the object itself.
    private List<FormCodeEdit>? ValueEdits(Handler handler, IReadOnlyList<ParameterDeclarationNode> declared)
    {
        var held = declared.Skip(handler.IsArray ? 1 : 0).Zip(handler.Port.Parameters).Where(each => each.Second.UnwrapsValue)
            .Select(each => each.First.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edits = new List<FormCodeEdit>();
        foreach (var name in handler.Procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Where(name => held.Contains(name.IdentifierName) && !IsMemberName(name)))
        {
            if (_parents[name] is MemberAccessExpressionNode access
                && string.Equals(access.Member.IdentifierName, ValueMember, StringComparison.OrdinalIgnoreCase))
            {
                // an argument stays an expression: a ByRef parameter does not get the variable.
                var isArgument = _parents[access] is CallStatementNode or IndexExpressionNode or NamedArgumentNode;
                edits.Add(new(access.SourceLocation.Uri, access.SourceLocation.Range, "", "", isArgument ? $"({name.IdentifierName})" : name.IdentifierName));
            }
            else if (!IsUsedAsAValue(name))
            {
                return null;
            }
        }

        return edits;
    }

    // the declarations of a handler's parameters that the map gives another type, such as MSForms' ReturnBoolean, which is Boolean, ByRef.
    private static void PortParameters(Handler handler, IReadOnlyList<ParameterDeclarationNode> declared, List<FormCodeEdit> edits, HandlerMoves moves)
    {
        var offset = handler.IsArray ? 1 : 0;
        for (var index = 0; index < handler.Port.Parameters.Count; index++)
        {
            var parameter = handler.Port.Parameters[index];
            var written = declared[offset + index];
            if (!IsWrittenAgain(parameter))
            {
                continue;
            }

            moves.Parameters.Add(written);
            var range = written.SourceLocation.Range;
            var start = written.PassingRange?.Start is { } passing && passing.CompareTo(range.Start) < 0 ? passing : range.Start;
            edits.Add(new(written.SourceLocation.Uri, new SourceRange(start, range.End), "", "",
                $"{(parameter.ByRef ? "" : "ByVal ")}{written.Name} As {parameter.RDFormsType}"));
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

    // the header of a handler of an RDForms event, the index of a control array's element first.
    private static string HeaderOf(string name, bool isArray, IEnumerable<ParameterPort> parameters)
    {
        var declared = (isArray ? [$"{IndexParameter} As {IndexType}"] : Array.Empty<string>()).Concat(parameters.Select(Declaration));
        return $"Private Sub {name}({string.Join(", ", declared)})";
    }

    // the handler of the RDForms event, after the group's last procedure: Private, in the module's line ending, the legacy handlers called in order. One called
    // after a handler that takes Cancel is not called once Cancel is True.
    private string NewHandler(string name, IReadOnlyList<Handler> group)
    {
        var first = group[0];
        var arguments = string.Join(", ", NewParameterNames(first));
        var cancels = first.Port.Parameters.Any(parameter => string.Equals(parameter.Name, CancelParameter, StringComparison.OrdinalIgnoreCase));
        var lines = new List<string> { HeaderOf(name, first.IsArray, first.Port.Parameters) };
        for (var at = 0; at < group.Count; at++)
        {
            var call = arguments.Length > 0 ? $"{KeptNameOf(group[at])} {arguments}" : KeptNameOf(group[at]);
            string[] tests = [.. new[] { cancels && at > 0 ? $"Not {CancelParameter}" : string.Empty, GuardOf(group[at])! }.Where(test => test.Length > 0)];
            lines.Add(tests.Length > 0 ? $"    If {string.Join(" And ", tests)} Then {call}" : $"    {call}");
        }

        lines.Add("End Sub");
        return _newLine + string.Join(_newLine, lines);
    }

    // what is left of a renamed handler's old name where the port cannot tell what it calls.
    private static FormCodeWarning Renamed(string handler, HandlerMoves moves)
        => new(FormCodeEffect.Fails, "HandlerRenamed", handler, moves.OldNames[handler]);

    // a name bound to a handler the port renames, written in any module, and Me's member of its name in the form's module: its new name. One bound to nothing
    // that may be the form's, or a handler's old name in a string or in an expression that is not analyzed, stays, with a warning.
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

        // an unqualified name that is bound to nothing in another module is not a procedure of the form.
        return (node is MemberAccessExpressionNode ? MayBeOfTheForm(receiver) : _isForm)
            ? Use(name, name.IdentifierName, [], Renamed(name.IdentifierName, moves))
            : null;
    }
}
