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
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;

namespace RDCore.Symbols;

// the handlers of a form's events that RDForms raises under another name: Change and Click land on Changed and SelectionChanged, BeforeUpdate and Exit on
// Validate, AfterUpdate on Changed or Validated, Enter on GotFocus, and a UserForm's own events on Form_'s handlers. The handlers of one object that land on one
// RDForms event are a group. A group of one handler that every raise of the RDForms event stands for is renamed, with every name bound to it. Any other group
// keeps its procedures, under a name no RDForms event of the object reaches, and a handler of the RDForms event is written after the last of them, which calls
// each where the map's condition holds, in the order the legacy library raised them. A handler of an event that keeps its name and has other parameters in
// RDForms, as a key event or a double click of Microsoft Forms has, is a group of its own, which keeps its name and gets those parameters. A mouse event's X
// and Y are in another unit in RDForms: each read of them is converted. A group that cannot move stays whole, as it is written, and each of its handlers has a
// warning, as a handler of an event that gives distances in another unit has.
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

    // the events RDForms declares on its classes and never raises.
    private static readonly HashSet<string> EventsNeverRaised
        = new(StringComparer.OrdinalIgnoreCase) { "BeforeDragOver", "BeforeDropOrPaste", "Error", "Layout", "AddControl", "RemoveControl" };

    // what the types of RDForms' own start with, in the map: its constants and its objects.
    private const string RDFormsType = "RDForms.";

    // a handler the port moves: its procedure and the symbol that declares, the object whose event it handles, the name RDForms' handlers have for that object
    // (Form for a UserForm), how the event ports, and whether the legacy object never raises it.
    private sealed record Handler(MemberDeclarationNode Procedure, Symbol? Symbol, string Source, string Target, string Class, bool IsArray, bool IsForm, EventPort Port,
        bool IsNeverRaised)
    {
        // the name of RDForms' handler of the event.
        public string NewName => $"{Target}_{Port.RDFormsName}";

        // RDForms' handler of the event has the name this one has: only its parameters are written again.
        public bool KeepsItsName => Target == Source && !Port.IsRenamed;

        public IReadOnlyList<ParameterDeclarationNode> Declared { get; } = [.. Procedure.HeaderChildren.OfType<ParameterDeclarationNode>()];

        // the handler has parameters and RDForms' event has none, as the double click of a form.
        public bool LosesItsParameters => Declared.Count > 0 && !IsArray && Port.Parameters.Count == 0;

        // the names the code gives the parameters that held their value in an object, and are that value in RDForms.
        public HashSet<string> Unwrapped => Declared.Skip(IsArray ? 1 : 0).Zip(Port.Parameters).Where(each => each.Second.UnwrapsValue)
            .Select(each => each.First.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // the names the code gives X and Y, where RDForms gives them in another unit and the handler names them.
        public HashSet<string> Positions => !Port.CoordinatesInLegacyUnit ? []
            : Declared.Skip(IsArray ? 1 : 0).Zip(Port.Parameters).Where(each => IsAPosition(each.Second) && Names(each.First.Name))
                .Select(each => each.First.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // the parameters that RDForms gives another value than the legacy library: code that calls the handler must give that value too.
        public HashSet<string> Changed => Unwrapped.Concat(Positions).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private bool Names(string parameter) => Procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Any(name => string.Equals(name.IdentifierName, parameter, StringComparison.OrdinalIgnoreCase));
    }

    // what the port does to the handlers of the form: the use of each handler's procedure, the parameter declarations that use speaks for, the new name of
    // each handler it renames, by the handler's symbol, and the edit of each read of a mouse handler's X and Y.
    internal sealed class HandlerMoves
    {
        public static readonly HandlerMoves None = new();

        public Dictionary<MemberDeclarationNode, FormCodeUse> Procedures { get; } = new(ReferenceEqualityComparer.Instance);

        public HashSet<ParameterDeclarationNode> Parameters { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<SemanticId, string> Renamed { get; } = [];

        public Dictionary<string, string> OldNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<SyntaxNode, FormCodeEdit> Reads { get; } = new(ReferenceEqualityComparer.Instance);
    }

    // what becomes of the handlers of the form's module. Those of controls that are not known, a UserForm's without its .frx, are not known either: what the
    // port says of the missing file stands for them.
    private HandlerMoves MovesOfHandlers(IReadOnlyList<FormPortCode> readers)
    {
        var moves = new HandlerMoves();
        var procedures = _module.Syntax.Children.OfType<MemberDeclarationNode>().Where(procedure => procedure.MemberKind == MemberKind.Procedure).ToList();
        var handlers = procedures.Select(MovedHandlerOf).OfType<Handler>().ToList();
        foreach (var handler in handlers.Where(handler => handler.IsNeverRaised))
        {
            Keep(handler, moves);
        }

        var groups = handlers.Where(handler => !handler.IsNeverRaised)
            .GroupBy(handler => (Source: handler.Source.ToUpperInvariant(), handler.Port.RDFormsName))
            .Select(group => group.OrderBy(handler => handler.Port.LegacyOrder).ThenBy(handler => handler.Procedure.SourceLocation.Range.Start).ToList()).ToList();

        // a handler that gives its parameter to another (TextBox1_KeyPress KeyAscii) gives it a value once both move: where one of them stays, so does the other.
        var movable = groups.ToList();
        List<Handler> moving;
        do
        {
            moving = [.. movable.SelectMany(group => group)];
        }
        while (movable.RemoveAll(group => !CanMove(group, moving, readers)) > 0);

        foreach (var group in groups)
        {
            if (movable.Contains(group))
            {
                Move(group, moving, moves);
            }
            else
            {
                Stay(group, readers, moves);
            }
        }

        foreach (var procedure in procedures.Where(procedure => !moves.Procedures.ContainsKey(procedure)))
        {
            if (WarningOfHandler(procedure) is { } warning)
            {
                if (warning.Reason == "HandlerParameters" && AddedParameters(procedure) is { } added)
                {
                    moves.Procedures[procedure] = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [added]);
                }
                else
                {
                    Stay(procedure, warning, moves);
                }
            }
            else if (WarningOfANewHandler(procedure) is { } runs)
            {
                // it was no handler: the types of its parameters are written again as any other procedure's.
                moves.Procedures[procedure]
                    = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [], runs);
            }
        }

        return moves;
    }

    // the handler a procedure of the form's module is, where RDForms raises its event to a handler of another name, or with other parameters.
    private Handler? MovedHandlerOf(MemberDeclarationNode procedure)
    {
        if (!procedure.HeaderAlternatives.IsDefaultOrEmpty)
        {
            return null;
        }

        var found = SourcesOf(procedure.Name).Select(source => (source, Port: MovedPortOf(procedure, source)))
            .Where(each => each.Port is not null).ToList();
        return found is [var (source, port)]
            ? new Handler(procedure, NameOccurrences.DeclaredBy(_context, _module, procedure), source.Name,
                (source.IsForm ? _map.HandlerObjectOf(source.Name) : null) ?? source.Name, source.Class, source.IsArray, source.IsForm, port!,
                IsNeverRaised(source.Name, port!))
            : null;
    }

    // how the event ports, where RDForms raises it to a handler of another name, as one the map renames and each one of a UserForm, whose handlers are Form_'s, or
    // with parameters the handler does not declare. Those the port adds to a VB6 handler, which has none, are AddedParameters'.
    private EventPort? MovedPortOf(MemberDeclarationNode procedure, (string Name, string Class, bool IsArray, bool IsForm) source)
    {
        var raised = procedure.Name[(source.Name.Length + 1)..];
        var port = _map.EventOf(source.Class, raised);
        if (source.IsForm && _map.HandlerObjectOf(source.Name) is { } form)
        {
            return WarningOfTheFormsHandler(form, raised, port)?.Reason == "HandlerOfTheForm" ? PortOfTheForms(form, raised, port) : null;
        }

        return port is not null && !IsNeverRun(source.Class, raised)
            && (port.IsRenamed || (IsDeclaredBy(source.Class, raised) && !port.Parameters.Any(parameter => parameter.IsAdded)
                && WarningOfAControlsHandler(procedure, source, port) is not null))
            ? port : null;
    }

    // an event of the form, with the parameters RDForms' form gives it: VB6's, whose DblClick has none. One the map has no row for ports as it is.
    private EventPort? PortOfTheForms(string form, string raised, EventPort? port)
    {
        var given = ParametersOf(RDFormsLibraries.VB, form, port?.RDFormsName ?? raised) ?? 0;
        return port is not null ? port with { Parameters = [.. port.Parameters.Take(given)] }
            : given == 0 ? new(FormClass, raised, raised, [], CoordinatesInLegacyUnit: false, Note: null)
            : null;
    }

    // the parameters RDForms' event has after the legacy one's, which has none of its own, written before the ) of the handler's header: VB6's DblClick gets
    // Cancel. None where the code calls the handler, or could from another module, or where a name of the new parameters is the program's already.
    private FormCodeEdit? AddedParameters(MemberDeclarationNode procedure)
    {
        var (isArray, port) = SourcesOf(procedure.Name).Select(source => (source.IsArray, Port: _map.EventOf(source.Class, procedure.Name[(source.Name.Length + 1)..])))
            .FirstOrDefault(each => each.Port is not null);
        if (port is not { IsRenamed: false, Parameters: { Count: > 0 } parameters } || !parameters.All(parameter => parameter.IsAdded)
            || procedure is not { AccessModifier: AccessModifier.Private, ParameterListRange: { End: var end } } || !procedure.HeaderAlternatives.IsDefaultOrEmpty
            || procedure.HeaderChildren.OfType<ParameterDeclarationNode>().Count() != (isArray ? 1 : 0)
            || Writes(_module.Syntax, procedure.Name, withMembers: true) || parameters.Any(parameter => IsInReach(parameter.Name, procedure)))
        {
            return null;
        }

        var at = new SourcePosition(end.Line, end.Character - 1);
        return new(procedure.SourceLocation.Uri, new SourceRange(at, at), "", (isArray ? ", " : "") + string.Join(", ", parameters.Select(Declaration)));
    }

    // the module declares the name, or the procedure declares or uses it.
    private bool IsInReach(string name, MemberDeclarationNode procedure)
        => Declares(name) || Writes(procedure, name, withMembers: false);

    private bool Declares(string name) => _context.ScopeTree.TryGetScope(_module.Module, out var scope) && scope.DeclaredAs(name).Any();

    private bool Writes(SyntaxNode node, string name, bool withMembers) => node.WrittenDescendants().Any(written => string.Equals(name, written switch
    {
        SimpleNameExpressionNode used when withMembers || !IsMemberName(used) => used.IdentifierName,
        VariableDeclarationNode variable => variable.Name,
        ConstantDeclarationNode constant => constant.Name,
        _ => null,
    }, StringComparison.OrdinalIgnoreCase));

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
            else if (IsNeverRun(source.Class, raised))
            {
                return new(FormCodeEffect.NeverRuns, "HandlerNoEvent", procedure.Name);
            }
            else if (handled is not null && IsDeclaredBy(source.Class, raised) && WarningOfAControlsHandler(procedure, source, handled) is { } warning)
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

    // the legacy class declares the event, or every control has it.
    private bool IsDeclaredBy(string ofClass, string raised)
        => (ParametersOf(_map.Library, ofClass, raised) ?? ParametersOf(_map.Library, FormsPortMap.ExtenderClass, raised)) is not null;

    // the UserForm's class declares the event, and RDForms' class raises none that the port maps it to. A VB6 control's is not looked at.
    private bool IsNeverRun(string ofClass, string raised)
    {
        var name = _map.EventOf(ofClass, raised)?.RDFormsName ?? raised;
        return _map.LegacyUnit != LegacyUnit.Twips && IsDeclaredBy(ofClass, raised)
            && (EventsNeverRaised.Contains(name) || (ModelOf(ofClass) is { } model && model.Event(name) is null));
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

        return handled.Parameters.Any(IsWrittenAgain)
            ? WithCoordinates(handled, new(FormCodeEffect.Fails, "HandlerParameters", HeaderOf(name, source.IsArray, handled.Parameters)))
            : handled.CoordinatesInLegacyUnit ? new(FormCodeEffect.AnotherResult, "HandlerCoordinates")
            : null;
    }

    // a handler that is written again as the warning says gets X and Y in another unit too, where the event has them: a Scroll has distances.
    private static FormCodeWarning WithCoordinates(EventPort? handled, FormCodeWarning warning)
        => handled is { CoordinatesInLegacyUnit: true } && handled.Parameters.Any(IsAPosition) ? warning with { Also = "HandlerCoordinates" } : warning;

    private static bool IsAPosition(ParameterPort parameter) => parameter.Name is "X" or "Y";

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

    // one handler, which every raise of the RDForms event stands for: it is that event's handler.
    private static bool IsSingle(IReadOnlyList<Handler> group) => group is [{ Port.When: EventCondition.Always, Symbol: not null }];

    // whether the group's handlers move, with the others that do: what is not certain to run as it did stays.
    private bool CanMove(IReadOnlyList<Handler> group, IReadOnlyList<Handler> moving, IReadOnlyList<FormPortCode> readers)
    {
        var first = group[0];
        var parameters = first.Port.Parameters;
        var single = IsSingle(group);

        // two procedures of one name are in the branches of an #If: one handler that calls each would call the one that is compiled twice.
        return (first.KeepsItsName ? single : !IsTaken(first.NewName)) && !parameters.Any(parameter => parameter.RDFormsType.StartsWith(RDFormsType, StringComparison.Ordinal))
            && group.DistinctBy(handler => handler.Procedure.Name, StringComparer.OrdinalIgnoreCase).Count() == group.Count
            && group.All(handler => handler.Port.Parameters.Select(Declaration).SequenceEqual(parameters.Select(Declaration)))
            && group.All(handler => single || GuardOf(handler) is not null)
            && (single || group.All(handler => handler.Symbol is not null && !IsTaken(KeptNameOf(handler))))
            && group.All(handler => (handler.Declared.Count == (first.IsArray ? 1 : 0) + parameters.Count
                    || (handler.LosesItsParameters && single && CanLoseItsParameters(handler, readers)))
                && handler.Declared.All(parameter => !parameter.IsOptional && !parameter.IsParamArray))
            && !NewParameterNames(first).Contains(first.Source, StringComparer.OrdinalIgnoreCase)
            && group.All(handler => ValueEdits(handler, moving) is not null && ReadsOfPositions(handler, moving) is not null
                && IsGivenValues(handler, moving, readers));
    }

    // neither the handler nor a call of it uses the parameters.
    private bool CanLoseItsParameters(Handler handler, IReadOnlyList<FormPortCode> readers)
        => !handler.Declared.Any(parameter => Writes(handler.Procedure, parameter.Name, withMembers: false))
            && !readers.Any(reader => reader.NamesOf(handler).Any());

    // each handler of a group that cannot move stays, with a warning. What is said of a handler of the UserForm, or of one that keeps its name, has the header to
    // write, and stands but for a new name that is taken. A mouse handler that the code calls gets the legacy unit from it.
    private void Stay(IReadOnlyList<Handler> group, IReadOnlyList<FormPortCode> readers, HandlerMoves moves)
    {
        foreach (var handler in group)
        {
            var isTaken = !handler.KeepsItsName && IsTaken(handler.NewName);
            var effect = handler.Target == handler.Source ? EffectOfStaying(handler.Class, handler.Port) : FormCodeEffect.NeverRuns;
            var warning = (isTaken ? null : WarningOfHandler(handler.Procedure))
                ?? new(effect, isTaken ? "HandlerNameTaken" : "HandlerNotMoved", handler.NewName);
            var isCalled = readers.Any(reader => reader.NamesOf(handler).Any());
            Stay(handler.Procedure, !isCalled ? warning
                : warning.Also is not null ? warning with { Also = "HandlerCoordinatesCalled" }
                : warning.Reason == "HandlerCoordinates" ? warning with { Reason = "HandlerCoordinatesCalled" }
                : warning, moves);
        }
    }

    // the uses of a group's handlers: written again with RDForms' parameters, and renamed, or kept and called from a handler of the RDForms event.
    private void Move(IReadOnlyList<Handler> group, IReadOnlyList<Handler> moving, HandlerMoves moves)
    {
        var single = IsSingle(group);
        for (var at = 0; at < group.Count; at++)
        {
            var handler = group[at];
            var edits = ValueEdits(handler, moving)!;
            foreach (var (read, edit) in ReadsOfPositions(handler, moving)!)
            {
                moves.Reads[read] = edit;
            }

            PortParameters(handler, edits, moves);
            if (!handler.KeepsItsName)
            {
                Rename(handler, single ? handler.NewName : KeptNameOf(handler), handler.Symbol!.SemanticId, edits, moves);
            }

            if (!single && at == group.Count - 1)
            {
                var end = group.Select(each => each.Procedure.EndRange ?? each.Procedure.SourceLocation.Range).MaxBy(range => range.End).End;
                edits.Add(new(handler.Procedure.SourceLocation.Uri, new SourceRange(end, end), "", NewHandler(handler.NewName, group)));
            }

            moves.Procedures[handler.Procedure] =
                new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange ?? handler.Procedure.SourceLocation.Range, handler.Procedure.Name, edits);
        }
    }

    // a handler of an event the legacy object never raises, kept under a name no RDForms event reaches. Where the module already has that name it stays, and
    // runs if RDForms raises the event.
    private void Keep(Handler handler, HandlerMoves moves)
    {
        if (handler.Symbol is not { } symbol || IsTaken(KeptNameOf(handler)))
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
        => Declares(name)
            || _module.Syntax.WrittenDescendants().OfType<MemberDeclarationNode>().Any(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))
            || _module.Syntax.WrittenDescendants().OfType<SimpleNameExpressionNode>().Any(written => string.Equals(written.IdentifierName, name, StringComparison.OrdinalIgnoreCase));

    // the RDForms handler gives the parameter another type than the legacy one, or adds it.
    private static bool IsWrittenAgain(ParameterPort parameter)
        => parameter.UnwrapsValue || !string.Equals(parameter.LegacyType, parameter.RDFormsType, StringComparison.OrdinalIgnoreCase);

    // the handler passes a parameter otherwise than the RDForms event does: Microsoft Forms gives a mouse event's by value, and RDForms by reference.
    private static bool IsPassedOtherwise(ParameterDeclarationNode written, ParameterPort parameter)
        => (written.ParameterKind is ParameterKind.ExplicitByVal or ParameterKind.ImplicitByVal) == parameter.ByRef;

    // the uses of a handler's parameters that held their value in an object and are that value in RDForms, as MSForms' ReturnBoolean is a Boolean: what names
    // the value names the parameter. None can move where the code uses the object itself.
    private List<FormCodeEdit>? ValueEdits(Handler handler, IReadOnlyList<Handler> moving)
    {
        var held = handler.Unwrapped;
        var edits = new List<FormCodeEdit>();
        foreach (var name in handler.Procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Where(name => held.Contains(name.IdentifierName) && !IsMemberName(name)))
        {
            if (_parents[name] is MemberAccessExpressionNode access
                && string.Equals(access.Member.IdentifierName, ValueMember, StringComparison.OrdinalIgnoreCase))
            {
                // an argument stays an expression: a ByRef parameter does not get the variable.
                var isArgument = _parents[access] is CallStatementNode or IndexExpressionNode or NamedArgumentNode && !IsGivenAsAValue(access);
                edits.Add(new(access.SourceLocation.Uri, access.SourceLocation.Range, "", "", isArgument ? $"({name.IdentifierName})" : name.IdentifierName));
            }
            else if (!IsUsedAsAValue(name) && !IsGivenToAHandler(name, moving))
            {
                return null;
            }
        }

        return edits;
    }

    // the reads of a mouse handler's X and Y, each converted to the unit the code expects. One given to another handler that moves stands: that one converts it.
    // None can move where the code assigns X or Y, or gives one to a parameter that may assign it or is not known: RDForms gives the variable to the handlers
    // of the event that run after.
    private List<(SyntaxNode Read, FormCodeEdit Edit)>? ReadsOfPositions(Handler handler, IReadOnlyList<Handler> moving)
    {
        var reads = new List<(SyntaxNode, FormCodeEdit)>();
        foreach (var name in handler.Positions.SelectMany(position => OccurrencesOf(position, handler.Procedure)).Where(name => !IsGivenToAHandler(name, moving)))
        {
            if (!IsRead(name))
            {
                return null;
            }

            var isOperand = _parents[name] is VBOperatorExpression operation && ReferenceEquals(operation.WithoutParentheses(), operation);
            reads.Add((name, FormLengths.Position(name.SourceLocation, isOperand)));
        }

        return reads;
    }

    private IEnumerable<SimpleNameExpressionNode> OccurrencesOf(string variable, SyntaxNode within)
        => within.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Where(name => string.Equals(name.IdentifierName, variable, StringComparison.OrdinalIgnoreCase) && !IsMemberName(name));

    // a use of a variable that takes its value, and cannot give it another.
    private bool IsRead(SimpleNameExpressionNode name) => _parents[name] switch
    {
        VBOperatorExpression or PrintOutputItemNode or SelectCaseStatementNode or CaseRangeClauseNode => true,
        AssignmentStatementNode assignment => ReferenceEquals(assignment.Value, name),
        CallStatementNode call => IsGivenByValue(call.Callee, call.Arguments, name) || IsMoveOfTheForms(call.Callee),
        IndexExpressionNode call => IsGivenByValue(call.Callee, call.Arguments, name) || IsMoveOfTheForms(call.Callee),
        _ => false,
    };

    // Move of the form or of a control of it, which the resolver binds to nothing for a control of MSForms: it takes lengths, and gives none back.
    private bool IsMoveOfTheForms(ExpressionNode callee)
        => callee is MemberAccessExpressionNode access && string.Equals(access.Member.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(access) is var receiver && IsPortedMember(access, MoveMethod, receiver) && PlacedOf(receiver) != Placed.Unknown;

    // the declarations of a handler's parameters that RDForms gives another type or passes otherwise, as MSForms' ByVal ReturnBoolean, which is Boolean, ByRef.
    private static void PortParameters(Handler handler, List<FormCodeEdit> edits, HandlerMoves moves)
    {
        if (handler.LosesItsParameters)
        {
            moves.Parameters.UnionWith(handler.Declared);
            var (first, last) = (handler.Declared[0], handler.Declared[^1]);
            edits.Add(new(first.SourceLocation.Uri, new SourceRange(StartOf(first), last.SourceLocation.Range.End), "", "", string.Empty));
            return;
        }

        var offset = handler.IsArray ? 1 : 0;
        for (var index = 0; index < handler.Port.Parameters.Count; index++)
        {
            var parameter = handler.Port.Parameters[index];
            var written = handler.Declared[offset + index];
            if (!IsWrittenAgain(parameter) && !IsPassedOtherwise(written, parameter))
            {
                continue;
            }

            moves.Parameters.Add(written);
            edits.Add(new(written.SourceLocation.Uri, new SourceRange(StartOf(written), written.SourceLocation.Range.End), "", "",
                $"{(parameter.ByRef ? "" : "ByVal ")}{written.Name} As {parameter.RDFormsType}"));
        }
    }

    // where the declaration of the parameter starts, its ByVal or ByRef included.
    private static SourcePosition StartOf(ParameterDeclarationNode parameter)
        => parameter.PassingRange?.Start is { } passing && passing.CompareTo(parameter.SourceLocation.Range.Start) < 0 ? passing : parameter.SourceLocation.Range.Start;

    // a use of a parameter that reads or assigns its value, and not the object that held it: no member of it, no Set, no Is, no argument that could be given the
    // object.
    private bool IsUsedAsAValue(SimpleNameExpressionNode name) => _parents[name] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode or NamedArgumentNode => false,
        AssignmentStatementNode assignment => assignment.Kind != AssignmentKind.Set,
        VBBinaryOperatorExpressionNode operation => !string.Equals(operation.Token, Tokens.CompareIsOp, StringComparison.OrdinalIgnoreCase),
        CallStatementNode or IndexExpressionNode => IsGivenAsAValue(name),
        _ => true,
    };

    // an argument that is given to a ByVal parameter of a number, a String, a Boolean or a Date, which takes the value of the object as it takes the value: any
    // other could be given the object, or the variable.
    private bool IsGivenAsAValue(ExpressionNode argument) => ParameterGiven(argument).Parameter is
    {
        ParameterKind: ParameterKind.ExplicitByVal,
        ResolvedType: VBNumericType or VBStringType or VBBooleanType or VBDateType,
    };

    // an argument that is given to a handler that moves too, for a parameter that RDForms gives the same value in both once they do.
    private bool IsGivenToAHandler(ExpressionNode argument, IReadOnlyList<Handler> moving)
        => ParameterGiven(argument) is { Parameter: { } parameter, Callee: { } callee } && _bindings.Value(callee) is { } called
            && moving.Any(handler => handler.Symbol?.SemanticId == called && handler.Changed.Contains(parameter.Name));

    // the call an argument is of, and the parameter it is given to by its place; none where the callee is not known.
    private (ExpressionNode? Callee, VBParameterSymbol? Parameter) ParameterGiven(ExpressionNode argument) => _parents[argument] switch
    {
        CallStatementNode call => (call.Callee, ParameterOf(call.Callee, call.Arguments, argument)),
        IndexExpressionNode call => (call.Callee, ParameterOf(call.Callee, call.Arguments, argument)),
        _ => default,
    };

    // each name of the handler, in any module, is a call that gives the parameters that change those of another handler that moves: anything else the code
    // gives one is an object, or Nothing, which RDForms' parameter does not take, or a position in the legacy unit.
    private bool IsGivenValues(Handler handler, IReadOnlyList<Handler> moving, IReadOnlyList<FormPortCode> readers)
        => handler.Changed is { Count: 0 } || readers.All(reader => reader.NamesOf(handler).All(name => ReferenceEquals(reader, this)
            && ArgumentsOf(name) is { } arguments
            && handler.Declared.Index().Where(each => handler.Changed.Contains(each.Item.Name)).All(each =>
                arguments.ElementAtOrDefault(each.Index) is SimpleNameExpressionNode given && ProcedureOf(given) is { } giver
                && moving.Any(other => ReferenceEquals(other.Procedure, giver) && other.Changed.Contains(given.IdentifierName)))));

    // the names of the handler in the module, alone or after an object: each that is bound to it, and each bound to nothing that may be the form's.
    private IEnumerable<ExpressionNode> NamesOf(Handler handler)
        => _module.Syntax.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Where(name => string.Equals(name.IdentifierName, handler.Procedure.Name, StringComparison.OrdinalIgnoreCase))
            .Select(name => IsMemberName(name) ? (ExpressionNode)_parents[name] : name)
            .Where(named => _bindings.Value(named) is { } binding ? binding == handler.Symbol?.SemanticId
                : named is MemberAccessExpressionNode access ? MayBeOfTheForm(ReceiverOf(access)) : _isForm);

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
