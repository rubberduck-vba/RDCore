using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using EventDescription = RDCore.SDK.Runtime.Libraries.EventDescription;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;

namespace RDCore.Symbols;

// the handlers of a form's events that RDForms raises under another name: Change and Click land on Changed and SelectionChanged, BeforeUpdate and Exit on
// Validate, AfterUpdate on Changed or Validated, Enter on GotFocus, and a UserForm's own events on Form_'s handlers. The handlers of one object that land on one
// RDForms event are a group. A group of one handler that every raise of the RDForms event stands for is renamed, with every name bound to it. Any other group
// keeps its procedures, under a name no RDForms event of the object reaches, and a handler of the RDForms event is written after the last of them, which calls
// each where the map's condition holds, in the order the legacy library raised them. A handler of an event that keeps its name and has other parameters in
// RDForms, as a key event or a double click of Microsoft Forms has, is a group of its own, which keeps its name and gets those parameters. A mouse event's X
// and Y are in pixels in RDForms, but for those of a VB6 form or PictureBox, which are in its own scale in both: each read of them is converted. A VB6
// handler of one keeps its name and its parameters, and is such a group too where it names X or Y. A group that cannot move stays whole, as it is
// written, and each of its handlers has a warning, as a handler of an event that gives distances in another unit has.
internal sealed partial class FormPortCode
{
    // what the name of a kept handler ends with: no event has an underscore in its name, so RDForms raises none to it.
    private const string KeptSuffix = "_Legacy";

    // the texts about X and Y of a handler that stays, and of one that the code calls too.
    private const string Coordinates = "HandlerCoordinates";
    private const string CoordinatesOfACall = "HandlerCoordinatesCalled";

    // the parameter whose True, given back by a handler, refuses the leave: the handlers after the one that set it are not called.
    private const string CancelParameter = "Cancel";

    // the index an element of a control array raises its events with, before their own arguments (RDFormsForm.Raise).
    private const string IndexParameter = "Index";
    private const string IndexType = "Integer";

    // the events of a UserForm that its designer adds to the ones its class declares in MSForms.
    private static readonly HashSet<string> DesignerEvents
        = new(StringComparer.OrdinalIgnoreCase) { "Initialize", "Terminate", "Activate", "Deactivate", "Resize", "QueryClose" };

    // a handler the port moves: its procedure and the symbol that declares, the object whose event it handles, the name RDForms' handlers have for that object
    // (Form for a UserForm), how the event ports, and whether the legacy object never raises it.
    private sealed record Handler(FormPortCode Reader, MemberDeclarationNode Procedure, Symbol? Symbol, string Source, string Target, string Class, bool IsArray,
        bool IsForm, EventPort Port, bool IsNeverRaised) : Moving(Reader, Procedure, Symbol)
    {
        // the name of RDForms' handler of the event.
        public string NewName => $"{Target}_{Port.RDFormsName}";

        // RDForms' handler of the event has the name this one has: only its parameters are written again.
        public bool KeepsItsName => Target == Source && !Port.IsRenamed;

        public override HashSet<string> Unwrapped => Declared.Skip(IsArray ? 1 : 0).Zip(Port.Parameters).Where(each => each.Second.UnwrapsValue)
            .Select(each => each.First.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Positions => PositionsOf(Procedure, IsArray, Port);

        public override HashSet<string> Changed => Unwrapped.Concat(Positions).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // the names a handler gives X and Y, where RDForms gives them in another unit and the handler names them.
    private static HashSet<string> PositionsOf(MemberDeclarationNode procedure, bool isArray, EventPort port)
    {
        if (!port.CoordinatesInLegacyUnit)
        {
            return [];
        }

        var named = procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>().Select(name => name.IdentifierName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return procedure.HeaderChildren.OfType<ParameterDeclarationNode>().Skip(isArray ? 1 : 0).Zip(port.Parameters)
            .Where(each => IsAPosition(each.Second) && named.Contains(each.First.Name)).Select(each => each.First.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // what the port does to the handlers of the project, and to the procedures they give their values to: the use of each one's procedure, the parameter
    // declarations that use speaks for, the new name of each handler it renames, by the handler's symbol, and by its old name and its module, and the edit of
    // each read of a mouse handler's X and Y.
    internal sealed class HandlerMoves
    {
        public static readonly HandlerMoves None = new();

        public Dictionary<MemberDeclarationNode, FormCodeUse> Procedures { get; } = new(ReferenceEqualityComparer.Instance);

        public HashSet<ParameterDeclarationNode> Parameters { get; } = new(ReferenceEqualityComparer.Instance);

        public Dictionary<SemanticId, string> Renamed { get; } = [];

        public Dictionary<string, Dictionary<string, string>> OldNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<SyntaxNode, FormCodeEdit> Reads { get; } = new(ReferenceEqualityComparer.Instance);
    }

    // what becomes of the handlers of the project's modules, and of the procedures they give their values to. Those of controls that are not known, a UserForm's
    // without its .frx, are not known either: what the port says of the missing file stands for them.
    private static HandlerMoves MovesOfHandlers(IReadOnlyList<FormPortCode> readers)
    {
        var moves = new HandlerMoves();
        var handlers = readers.SelectMany(reader => reader.MovedHandlers()).ToList();
        foreach (var handler in handlers.Where(handler => handler.IsNeverRaised))
        {
            handler.Reader.Keep(handler, moves);
        }

        var groups = handlers.Where(handler => !handler.IsNeverRaised)
            .GroupBy(handler => (handler.Reader, Source: handler.Source.ToUpperInvariant(), handler.Port.RDFormsName))
            .Select(group => group.OrderBy(handler => handler.Port.LegacyOrder).ThenBy(handler => handler.Procedure.SourceLocation.Range.Start).ToList()).ToList();

        // a handler that gives its parameter to another procedure (TextBox1_KeyPress KeyAscii) gives it a value once both move: where one of them stays, so does
        // the other.
        var movable = groups.ToList();
        var taking = TakersOf(readers, handlers.Select(handler => handler.Procedure).ToHashSet<MemberDeclarationNode>(ReferenceEqualityComparer.Instance));
        List<Moving> moving;
        int staying;
        do
        {
            moving = [.. movable.SelectMany(group => group), .. taking.SelectMany(group => group)];
            staying = movable.RemoveAll(group => !group[0].Reader.CanMove(group, moving, readers)) + taking.RemoveAll(group => !CanTakeValues(group, moving, readers));
        }
        while (staying > 0);

        foreach (var group in groups)
        {
            if (movable.Contains(group))
            {
                group[0].Reader.Move(group, moving, readers, moves);
            }
            else
            {
                group[0].Reader.Stay(group, readers, moves);
            }
        }

        foreach (var taker in taking.SelectMany(group => group))
        {
            TakeValues(taker, moving, moves);
        }

        // the variables of another form's module that its own port left are RDForms' once no form of the library is.
        foreach (var reader in readers.Where(reader => reader._isForm || reader._own is null || reader._project.IsWhole))
        {
            reader.SettleOtherProcedures(moves);
        }

        return moves;
    }

    private IEnumerable<MemberDeclarationNode> Procedures
        => _module.Syntax.Children.OfType<MemberDeclarationNode>().Where(procedure => procedure.MemberKind == MemberKind.Procedure);

    // the handlers of the module whose events RDForms raises otherwise. In a module that is not the form's, those of a variable that the port declares as
    // RDForms' class, and those that the form's own port left.
    private IEnumerable<Handler> MovedHandlers()
        => Procedures.Where(procedure => _isForm || (_project.IsWhole && (IsLeftByItsPort(procedure) || IsOfAnRDFormsVariable(procedure))))
            .Select(MovedHandlerOf).OfType<Handler>();

    private bool IsOfAnRDFormsVariable(MemberDeclarationNode procedure) => _held.Value.Any(held => held.IsRDForms && Handles(procedure.Name, held.Name));

    // a handler that the port of its own form left, as when it gives its KeyAscii to a procedure that a form not ported yet calls too: it still declares the
    // object that held the value.
    private bool IsLeftByItsPort(MemberDeclarationNode procedure)
        => IsPortedBefore && ValuesTakenBy(procedure).Count > 0
            && DesignedSources().Any(source => source.Name.Length > 0 && Handles(procedure.Name, source.Name));

    // a parameter of a handler of another form, which the port of that form writes again or warns about, or did.
    private bool IsOfAHandlerOfItsOwnForm(ParameterDeclarationNode parameter)
        => _own is not null && ProcedureOf(parameter) is { } handler
            && (IsLeftByItsPort(handler) || _own.DesignedSources().Any(source => source.Name.Length > 0 && Handles(handler.Name, source.Name)));

    // the module of a UserForm that an earlier port made RDForms'.
    private bool IsPortedBefore
        => !_isForm && _map.Library != FormsPortMap.VB6.Library && _module.Designer is { Kind: FormDesignerKind.RDForms };

    // what is said of the procedures that no move is made of: the parameters RDForms adds to a handler are written, where it can take them.
    private void SettleOtherProcedures(HandlerMoves moves)
    {
        foreach (var procedure in Procedures.Where(procedure => !moves.Procedures.ContainsKey(procedure)
            && (_isForm || IsLeftByItsPort(procedure) || _held.Value.Any(held => Handles(procedure.Name, held.Name)))))
        {
            var isRDForms = _isForm || !_held.Value.Any(held => !held.IsRDForms && Handles(procedure.Name, held.Name));
            var renamed = !_isForm && MovedHandlerOf(procedure) is { KeepsItsName: false } handler
                ? new FormCodeWarning(EffectOfStaying(handler.Class, handler.Port), "HandlerNotMoved", handler.NewName) : null;
            if ((WarningOfHandler(procedure) ?? renamed) is { } warning)
            {
                if (isRDForms && warning.Reason == "HandlerParameters" && AddedParameters(procedure) is { } added)
                {
                    moves.Procedures[procedure] = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [added]);
                    continue;
                }

                // a handler of a variable that stays of the old class is for the ported form alone. One that would not compile for RDForms' class compiles while
                // the variable is of the old one, which takes no control of the ported form.
                Stay(procedure, isRDForms ? warning : warning with
                {
                    Effect = warning.Effect == FormCodeEffect.DoesNotCompile ? FormCodeEffect.NeverRuns : warning.Effect,
                    IsOfAPortedFormOnly = true,
                }, moves);
            }
            else if (isRDForms && WarningOfANewHandler(procedure) is { } runs)
            {
                // it was no handler: the types of its parameters are written again as any other procedure's.
                moves.Procedures[procedure]
                    = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [], runs);
            }
        }
    }

    // the handler a procedure of the module is, where RDForms raises its event to a handler of another name, or with other parameters.
    private Handler? MovedHandlerOf(MemberDeclarationNode procedure)
    {
        if (!procedure.HeaderAlternatives.IsDefaultOrEmpty)
        {
            return null;
        }

        var found = SourcesOf(procedure.Name).Select(source => (source, Port: MovedPortOf(procedure, source)))
            .Where(each => each.Port is not null).ToList();
        return found is [var (source, port)]
            ? new Handler(this, procedure, NameOccurrences.DeclaredBy(_context, _module, procedure), source.Name,
                (source.IsForm ? _map.HandlerObjectOf(source.Name) : null) ?? source.Name, source.Class, source.IsArray, source.IsForm, port!,
                IsNeverRaised(source.Name, port!))
            : null;
    }

    // how the event ports, where RDForms raises it to a handler of another name, as one the map renames and each one of a UserForm, whose handlers are Form_'s, or
    // with parameters the handler does not declare or in another unit. Those the port adds to a VB6 handler, which has none, are AddedParameters'.
    private EventPort? MovedPortOf(MemberDeclarationNode procedure, (string Name, string Class, bool IsArray, bool IsForm) source)
    {
        var raised = procedure.Name[(source.Name.Length + 1)..];
        var port = _map.EventOf(source.Class, raised);
        if (source.IsForm && _map.HandlerObjectOf(source.Name) is { } form)
        {
            return WarningOfTheFormsHandler(form, raised, port)?.Reason == "HandlerOfTheForm" ? port ?? UnchangedPortOf(raised) : null;
        }

        return port is not null && !IsNeverRun(source.Class, raised)
            && (port.IsRenamed || (IsDeclaredBy(source.Class, raised) && !port.Parameters.Any(parameter => parameter.IsAdded)
                && WarningOfAnObjectsHandler(procedure, source, port) is not null))
            ? port : null;
    }

    // an event of the form that the map has no row for ports as it is: RDForms' form raises it with no parameters either. One that has some is not known.
    private EventPort? UnchangedPortOf(string raised)
        => ComponentClasses.Form.Event(raised) is { Parameters: [] } own
            ? new(FormClass, own.Name, own.Name, [], CoordinatesInLegacyUnit: false, Note: null)
            : null;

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
            if (source.IsForm && _map.HandlerObjectOf(source.Name) is { } form)
            {
                if (WarningOfTheFormsHandler(form, raised, handled) is { } own)
                {
                    return own;
                }
            }
            else if (IsNeverRun(source.Class, raised))
            {
                // RDForms declares some of the events it never raises, and a handler of one is compared with it as any other is.
                var isCompared = _map.LegacyUnit != LegacyUnit.Twips && ModelOf(source.Class)?.Event(raised) is not null;
                return new(isCompared && handled is { IsRenamed: false } && DoesNotMatch(procedure, source.IsArray, handled)
                    ? EffectOfNotMatching(procedure) : FormCodeEffect.NeverRuns, "HandlerNoEvent", procedure.Name);
            }
            else if (handled is not null && IsDeclaredBy(source.Class, raised)
                && WarningOfAnObjectsHandler(procedure, source, handled) is { } warning)
            {
                return warning;
            }
        }

        return null;
    }

    // the handlers of an RDForms form's events are Form_'s, with the parameters the map gives them; the handler keeps its own names for those.
    private FormCodeWarning? WarningOfTheFormsHandler(string form, string raised, EventPort? handled)
    {
        if (!DesignerEvents.Contains(raised) && ParametersOf(_map.Library, FormClass, raised) is null)
        {
            return null;
        }

        var name = handled?.RDFormsName ?? raised;
        return IsRaisedByAnRDFormsForm(name)
            ? WithCoordinates(handled, new(FormCodeEffect.NeverRuns, "HandlerOfTheForm", HeaderOf($"{form}_{name}", isArray: false, handled?.Parameters ?? [])))
            : new(FormCodeEffect.NeverRuns, "HandlerNoEvent", $"{FormClass}_{raised}");
    }

    // RDForms' class has the event of the name, and raises it.
    private static bool Raises(ComponentClass model, string name) => model.Event(name) is { IsRaised: true };

    private static bool IsRaisedByAnRDFormsForm(string name) => Raises(ComponentClasses.Form, name);

    // the legacy class declares the event.
    private bool IsDeclaredBy(string ofClass, string raised)
        => EventsOf(ofClass).Any(declared => string.Equals(declared.Name, raised, StringComparison.OrdinalIgnoreCase));

    // the legacy class declares the event, and RDForms' class raises none that the port maps it to.
    private bool IsNeverRun(string ofClass, string raised)
        => IsDeclaredBy(ofClass, raised) && ModelOf(ofClass) is { } model && !Raises(model, _map.EventOf(ofClass, raised)?.RDFormsName ?? raised);

    // a handler of a control, or of a VB6 form, whose handlers are named as an RDForms form's are.
    private FormCodeWarning? WarningOfAnObjectsHandler(
        MemberDeclarationNode procedure, (string Name, string Class, bool IsArray, bool IsForm) source, EventPort handled)
    {
        var name = $"{source.Name}_{handled.RDFormsName}";
        if (handled.IsRenamed)
        {
            // one that gets distances in another unit is written again, and not called from RDForms' handler: its parameters are the old ones.
            if (handled.CoordinatesInLegacyUnit)
            {
                return WithCoordinates(handled, new(EffectOfStaying(source.Class, handled), "HandlerParameters", HeaderOf(name, source.IsArray, handled.Parameters)));
            }

            return procedure.HeaderAlternatives.IsDefaultOrEmpty ? null : new(EffectOfStaying(source.Class, handled), "HandlerNotMoved", name);
        }

        // a VB6 handler has the parameters RDForms' event has, and only the unit of X and Y is another.
        if (_map.LegacyUnit == LegacyUnit.Twips && !handled.Parameters.Any(parameter => parameter.IsAdded))
        {
            return PositionsOf(procedure, source.IsArray, handled).Count == 0 ? null
                : new(FormCodeEffect.AnotherResult, Coordinates, FormLengths.OfPositions(_map.LegacyUnit));
        }

        return DoesNotMatch(procedure, source.IsArray, handled)
            ? WithCoordinates(handled, new(EffectOfNotMatching(procedure), "HandlerParameters", HeaderOf(name, source.IsArray, handled.Parameters)))
            : null;
    }

    private static bool DoesNotMatch(MemberDeclarationNode procedure, bool isArray, EventPort handled)
        => handled.Parameters.Any(IsWrittenAgain) || IsPassedOtherwise(procedure, isArray, handled.Parameters);

    // a handler that does not match its event is refused with anything in it, and never called with nothing in it.
    private FormCodeEffect EffectOfNotMatching(MemberDeclarationNode procedure)
        => ClassModuleEventSemantics.IsEmptyHandler(procedure, Trivia, new StaticSemanticsOptions([])) ? FormCodeEffect.NeverRuns : FormCodeEffect.DoesNotCompile;

    // a handler that is written again as the warning says gets X and Y in another unit too, where the event has them: a Scroll has distances.
    private FormCodeWarning WithCoordinates(EventPort? handled, FormCodeWarning warning)
        => handled is { CoordinatesInLegacyUnit: true } && handled.Parameters.Any(IsAPosition)
            ? warning with { Also = Coordinates, AlsoArguments = FormLengths.OfPositions(_map.LegacyUnit) }
            : warning;

    // what is said of X and Y where the code calls the handler too: the calls give them in the legacy unit.
    private static FormCodeWarning OfACalledHandler(FormCodeWarning warning) => warning switch
    {
        { Reason: Coordinates } => warning with { Reason = CoordinatesOfACall },
        { Also: Coordinates } => warning with { Also = CoordinatesOfACall },
        _ => warning,
    };

    private static bool IsAPosition(ParameterPort parameter) => parameter.Name is "X" or "Y";

    // the number of parameters of an event, as the class of a library declares it; none where it does not.
    private static int? ParametersOf(string library, string ofClass, string raised)
        => RDFormsLibraries.Instance.TryGet(library, out var description)
            ? description.Classes.FirstOrDefault(declared => string.Equals(declared.Name, ofClass, StringComparison.OrdinalIgnoreCase))
                ?.Events.FirstOrDefault(declared => string.Equals(declared.Name, raised, StringComparison.OrdinalIgnoreCase))?.Parameters.Length
            : null;

    // the events a control of a class of the map raises: its class's, in each library of the map that has the class and a description (ComctlLib, which has
    // none, is an earlier version of MSComctlLib), and every control's.
    private IEnumerable<EventDescription> EventsOf(string ofClass)
        => EventsOfTypes(_map.TypeOf(ofClass)?.LegacyName, FormsPortMap.ExtenderClass);

    private IEnumerable<EventDescription> EventsOfTypes(params string?[] classes)
        => _map.Types.Where(type => classes.Contains(type.LegacyName))
            .SelectMany(type => RDFormsLibraries.Instance.TryGet(type.LegacyLibrary, out var description)
                ? description.Classes.Where(declared => declared.Name == type.LegacyName).SelectMany(declared => declared.Events)
                : []);

    // a handler that keeps its name runs where RDForms raises an event of that name, which is not the one it handled.
    private FormCodeEffect EffectOfStaying(string ofClass, EventPort handled)
        => ModelOf(ofClass) is { } model && Raises(model, handled.LegacyName) ? FormCodeEffect.AnotherResult : FormCodeEffect.NeverRuns;

    // a procedure that stays as it is written, its header too: what its warning says stands for the types of its parameters.
    private static void Stay(MemberDeclarationNode procedure, FormCodeWarning warning, HandlerMoves moves)
    {
        moves.Procedures[procedure]
            = new(procedure.SourceLocation.Uri, procedure.NameRange ?? procedure.SourceLocation.Range, procedure.Name, [], warning);
        moves.Parameters.UnionWith(procedure.HeaderChildren.OfType<ParameterDeclarationNode>());
    }

    // the objects a procedure's name may handle an event of (MS-VBAL §5.3.1.8): a form's controls, a control array once, the form, and what a WithEvents
    // variable of the module holds, which raises to it the events of its own class and none of the ones MSForms' extender adds.
    private IEnumerable<(string Name, string Class, bool IsArray, bool IsForm)> SourcesOf(string procedure)
        => (_isForm || IsPortedBefore ? DesignedSources() : [])
            .Where(source => source.Name.Length > 0 && Handles(procedure, source.Name))
            .Concat(_held.Value.Where(held => Handles(procedure, held.Name) && !IsOfTheExtenderAlone(held.Class, procedure[(held.Name.Length + 1)..]))
                .Select(held => (held.Name, held.Class, IsArray: false, IsForm: false)));

    private static bool Handles(string procedure, string source)
        => procedure.Length > source.Length + 1 && procedure.StartsWith($"{source}_", StringComparison.OrdinalIgnoreCase);

    // the form's controls and the form. Those of a UserForm that an earlier port made RDForms' are of the classes that MSForms had for them.
    private IEnumerable<(string Name, string Class, bool IsArray, bool IsForm)> DesignedSources()
        => !_isForm ? (_module.Designer?.AllControls() ?? [])
            .Select(control => (control.Name, Class: _map.LegacyTypeOf($"{RDFormsLibraries.RDForms}.{control.Class.Name}")?.LegacyName ?? string.Empty,
                IsArray: false, IsForm: false))
            .Where(control => control.Class.Length > 0).Append((FormClass, FormClass, IsArray: false, IsForm: true))
            : (_designer?.AllControls() ?? [])
            .Where(control => control.Class.Name is not null)
            .GroupBy(control => control.Name, StringComparer.OrdinalIgnoreCase)
            .Select(array => (Name: array.First().Name, Class: ClassOf(array.First().Class), IsArray: array.Any(control => control.Index is not null), IsForm: false))
            .Append((Name: _designer?.Class.Name ?? string.Empty, Class: _designer?.Class.Name ?? string.Empty, IsArray: false, IsForm: true));

    // the WithEvents variables that hold objects of RDForms once the form is ported, each with the class the map has for it, and whether its class is RDForms'
    // then. In another module, while a form of the library is left, the program may give one a control of either form.
    private IEnumerable<(string Name, string Class, bool IsRDForms)> HeldObjects()
    {
        foreach (var variable in _module.Syntax.WrittenDescendants().OfType<VariableDeclarationNode>().Where(variable => variable.IsWithEvents))
        {
            if (variable.Children.OfType<AsTypeExpressionNode>().FirstOrDefault() is { } type && IsPortedType(type.TypeName, type.QualifierName, type)
                && TypeOf(type.TypeName, type.QualifierName) is { Kind: TypePortKind.Class } port)
            {
                var isRDForms = IsOfRDForms;
                if (isRDForms || !_isForm)
                {
                    yield return (variable.Name, Qualified(port.LegacyName, port.LegacyLibrary == _map.Library ? null : port.LegacyLibrary), isRDForms);
                }
            }
        }
    }

    // Enter, Exit, BeforeUpdate and AfterUpdate, which MSForms' extender raises to the form's handlers, and to no variable.
    private bool IsOfTheExtenderAlone(string ofClass, string raised)
        => IsDeclaredBy(ofClass, raised) && !EventsOfTypes(_map.TypeOf(ofClass)?.LegacyName)
            .Any(declared => string.Equals(declared.Name, raised, StringComparison.OrdinalIgnoreCase));

    private string ClassOf(FormControlClass type) => PortedClassOf(type.Library, type.Name!) ?? Qualified(type.Name!, type.Library);

    // a handler of an event the control never raises, by the map (a ListBox of MSForms whose MultiSelect is not 0 raises no Click): it never ran, and the
    // port keeps it, called by nothing.
    private bool IsNeverRaised(string control, EventPort port) => _isForm && _suppresses(control, port.NeverRaisedWhen);

    // one handler, which every raise of the RDForms event stands for: it is that event's handler.
    private static bool IsSingle(IReadOnlyList<Handler> group) => group is [{ Port.When: EventCondition.Always, Symbol: not null }];

    // whether the group's handlers move, with the others that do: what is not certain to run as it did stays.
    private bool CanMove(IReadOnlyList<Handler> group, IReadOnlyList<Moving> moving, IReadOnlyList<FormPortCode> readers)
    {
        var first = group[0];
        var parameters = first.Port.Parameters;
        var single = IsSingle(group);

        // two procedures of one name are in the branches of an #If: one handler that calls each would call the one that is compiled twice.
        return (first.KeepsItsName ? single : !IsTaken(first.NewName)) && (!first.Port.CoordinatesInLegacyUnit || parameters.Any(IsAPosition))
            && group.DistinctBy(handler => handler.Procedure.Name, StringComparer.OrdinalIgnoreCase).Count() == group.Count
            && group.All(handler => handler.Port.Parameters.Select(Declaration).SequenceEqual(parameters.Select(Declaration)))
            && group.All(handler => single || GuardOf(handler) is not null)
            // whether the list a variable holds ever raised the event is not known.
            && !group.Any(handler => handler.Port.NeverRaisedWhen != EventSuppression.None
                && _held.Value.Any(held => string.Equals(held.Name, handler.Source, StringComparison.OrdinalIgnoreCase)))
            && (single || group.All(handler => handler.Symbol is not null && !IsTaken(KeptNameOf(handler))))
            && group.All(handler => handler.Declared.Count == (first.IsArray ? 1 : 0) + parameters.Count
                && handler.Declared.All(parameter => !parameter.IsOptional && !parameter.IsParamArray))
            && !NewParameterNames(first).Contains(first.Source, StringComparer.OrdinalIgnoreCase)
            && group.All(handler => ValueEdits(handler, moving) is not null && ReadsOfPositions(handler, moving, readers) is not null
                && IsGivenValues(handler, moving, readers));
    }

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
            Stay(handler.Procedure, readers.Any(reader => reader.NamesOf(handler).Any()) ? OfACalledHandler(warning) : warning, moves);
        }
    }

    // the uses of a group's handlers: written again with RDForms' parameters, and renamed, or kept and called from a handler of the RDForms event.
    private void Move(IReadOnlyList<Handler> group, IReadOnlyList<Moving> moving, IReadOnlyList<FormPortCode> readers, HandlerMoves moves)
    {
        var single = IsSingle(group);
        for (var at = 0; at < group.Count; at++)
        {
            var handler = group[at];
            var edits = ValueEdits(handler, moving)!;
            foreach (var (read, edit) in ReadsOfPositions(handler, moving, readers)!)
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
    private void Rename(Handler handler, string name, SemanticId symbol, List<FormCodeEdit> edits, HandlerMoves moves)
    {
        edits.Add(new(handler.Procedure.SourceLocation.Uri, handler.Procedure.NameRange!.Value, "", "", name));
        moves.Renamed[symbol] = name;
        if (!moves.OldNames.TryGetValue(handler.Procedure.Name, out var modules))
        {
            moves.OldNames[handler.Procedure.Name] = modules = [];
        }

        modules[_module.Module.AbsoluteUri] = name;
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
    private static bool IsPassedOtherwise(MemberDeclarationNode procedure, bool isArray, IReadOnlyList<ParameterPort> parameters)
        => procedure.HeaderChildren.OfType<ParameterDeclarationNode>().Skip(isArray ? 1 : 0).Zip(parameters)
            .Any(each => IsPassedOtherwise(each.First, each.Second));

    private static bool IsPassedOtherwise(ParameterDeclarationNode written, ParameterPort parameter)
        => (written.ParameterKind is ParameterKind.ExplicitByVal or ParameterKind.ImplicitByVal) == parameter.ByRef;

    // the uses of the parameters that held their value in an object and are that value in RDForms, as MSForms' ReturnBoolean is a Boolean: what names
    // the value names the parameter. None can move where the code uses the object itself.
    private List<FormCodeEdit>? ValueEdits(Moving handler, IReadOnlyList<Moving> moving)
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
                var isArgument = _parents[access] is CallStatementNode or IndexExpressionNode or NamedArgumentNode
                    or KeywordStatementNode { Token: Tokens.RaiseEvent } && !IsGivenAsAValue(access);
                edits.Add(new(access.SourceLocation.Uri, access.SourceLocation.Range, "", "", isArgument ? $"({name.IdentifierName})" : name.IdentifierName));
            }
            else if (!IsUsedAsAValue(name) && !IsGivenToAMoving(name, moving))
            {
                return null;
            }
        }

        return edits;
    }

    // the reads of a mouse handler's X and Y, each converted to the unit the code expects. One given to another handler that moves stands: that one converts it.
    // None can move where the code assigns X or Y, or gives one to a parameter that may assign it or is not known: RDForms gives the variable to the handlers
    // of the event that run after.
    private List<(SyntaxNode Read, FormCodeEdit Edit)>? ReadsOfPositions(
        Handler handler, IReadOnlyList<Moving> moving, IReadOnlyList<FormPortCode> readers)
    {
        var reads = new List<(SyntaxNode, FormCodeEdit)>();
        foreach (var name in handler.Positions.SelectMany(position => OccurrencesOf(position, handler.Procedure)).Where(name => !IsGivenToAMoving(name, moving)))
        {
            if (!IsRead(name, readers))
            {
                return null;
            }

            var isOperand = _parents[name] is VBOperatorExpression operation && ReferenceEquals(operation.WithoutParentheses(), operation);
            reads.Add((name, FormLengths.Position(_map.LegacyUnit, name.SourceLocation, isOperand)));
        }

        return reads;
    }

    // a use of a variable that takes its value, and cannot give it another.
    private bool IsRead(SimpleNameExpressionNode name, IReadOnlyList<FormPortCode> readers) => _parents[name] switch
    {
        VBOperatorExpression or PrintOutputItemNode or SelectCaseStatementNode or CaseRangeClauseNode or GraphicsPointNode => true,
        AssignmentStatementNode assignment => ReferenceEquals(assignment.Value, name),
        CallStatementNode call => IsGivenToBeRead(call.Callee, call.Arguments, name, readers),
        IndexExpressionNode call => IsGivenToBeRead(call.Callee, call.Arguments, name, readers),
        KeywordStatementNode { Token: Tokens.RaiseEvent } => IsGivenToAnEvent(name),
        _ => false,
    };

    // an event of the class that passes the position on. A handler of it that assigns a ByRef parameter gives the handler here the value back, which matters
    // only where the position is named again: Microsoft Forms gives it by value.
    private bool IsGivenToAnEvent(SimpleNameExpressionNode name)
        => ParameterGiven(name).Parameter is { } parameter && (parameter.ParameterKind == ParameterKind.ExplicitByVal
            || (parameter.ResolvedType is VBSingleType or VBVariantType && ProcedureOf(name) is { } procedure
                && OccurrencesOf(name.IdentifierName, procedure).Count() == 1));

    private bool IsGivenToBeRead(
        ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, SimpleNameExpressionNode name, IReadOnlyList<FormPortCode> readers)
        => IsGivenByValue(callee, arguments, name) || IsMoveOfTheForms(callee)
            || (ParameterOf(callee, arguments, name) is { } parameter && IsOnlyRead(parameter, readers));

    // a ByRef parameter that its procedure only reads takes the converted value as it takes X: X * 15 is a Single, as X is, which a Single or a Variant
    // parameter takes. X given to one of another type is a compile error, and stays one. The procedure that runs is known where the form, a standard
    // module or the module itself declares it: another class may be an interface, whose procedures are another class's.
    private bool IsOnlyRead(VBParameterSymbol parameter, IReadOnlyList<FormPortCode> readers)
    {
        var module = NameOccurrences.ModuleOf(parameter.Uri);
        return (module.AbsoluteUri == _form.AbsoluteUri || module.AbsoluteUri == _module.Module.AbsoluteUri
                || NameOccurrences.SymbolOf(_context, new SemanticId(module)) is VBStandardModuleSymbol)
            && parameter.ResolvedType is VBSingleType or VBVariantType
            && readers.FirstOrDefault(reader => reader._module.Module.AbsoluteUri == module.AbsoluteUri)
                ?._parameters.Value.GetValueOrDefault(parameter.SemanticId) is { References: { Writes: 0, PassedAsArguments: 0 } };
    }

    // Move of the form or of a control of it, which the resolver binds to nothing for a control of MSForms: it takes lengths, and gives none back.
    private bool IsMoveOfTheForms(ExpressionNode callee)
        => callee is MemberAccessExpressionNode access && string.Equals(access.Member.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(access) is var receiver && IsPortedMember(access, MoveMethod, receiver) && PlacedOf(receiver) != Placed.Unknown;

    // the declarations of a handler's parameters that RDForms gives another type or passes otherwise, as MSForms' ByVal ReturnBoolean, which is Boolean, ByRef.
    private static void PortParameters(Handler handler, List<FormCodeEdit> edits, HandlerMoves moves)
    {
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
            edits.Add(ParameterEdit(written, parameter.ByRef ? "" : "ByVal ", parameter.RDFormsType));
        }
    }

    // a use of a parameter that reads or assigns its value, and not the object that held it: no member of it, no Set, no Is, no argument that could be given the
    // object.
    private bool IsUsedAsAValue(SimpleNameExpressionNode name) => _parents[name] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode => false,
        AssignmentStatementNode assignment => assignment.Kind != AssignmentKind.Set,
        VBBinaryOperatorExpressionNode operation => !string.Equals(operation.Token, Tokens.CompareIsOp, StringComparison.OrdinalIgnoreCase),
        CallStatementNode or IndexExpressionNode or NamedArgumentNode or KeywordStatementNode { Token: Tokens.RaiseEvent } => IsGivenAsAValue(name),
        _ => true,
    };

    // an argument that is given to a ByVal parameter of a number, a String, a Boolean or a Date, or as the index of an array, which takes the value of the
    // object as it takes the value: any other could be given the object, or the variable.
    private bool IsGivenAsAValue(ExpressionNode argument) => ParameterGiven(argument).Parameter is
    {
        ParameterKind: ParameterKind.ExplicitByVal,
        ResolvedType: VBNumericType or VBStringType or VBBooleanType or VBDateType,
    } || (_parents[argument] is IndexExpressionNode { Callee: var array } && SymbolOf(array) is ITypedSymbol { ResolvedType: VBArrayType } declared
        && declared is VBLocalVariableSymbol or VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol);

    // an argument that is given to a procedure that moves too, for a parameter that has the same value in both once they do.
    private bool IsGivenToAMoving(ExpressionNode argument, IReadOnlyList<Moving> moving)
        => ParameterGiven(argument) is { Parameter: { } parameter, Callee: { } callee } && _bindings.Value(callee) is { } called
            && moving.Any(taker => taker.Symbol?.SemanticId == called && taker.Changed.Contains(parameter.Name));

    // the call an argument is of, or the event it is raised with, and the parameter it is given to by its place or its name; none where the callee is not known.
    private (ExpressionNode? Callee, VBParameterSymbol? Parameter) ParameterGiven(ExpressionNode argument) => _parents[argument] switch
    {
        NamedArgumentNode named => ParameterGiven(named).Callee is { } callee
            ? (callee, ParametersOf(SymbolOf(callee)).FirstOrDefault(parameter => string.Equals(parameter.Name, named.Name, StringComparison.OrdinalIgnoreCase)))
            : default,
        KeywordStatementNode raise when RaisedBy(raise) is var (raised, given) => (raised, ParameterOf(raised, given, argument)),
        CallStatementNode call => (call.Callee, ParameterOf(call.Callee, call.Arguments, argument)),
        IndexExpressionNode call => (call.Callee, ParameterOf(call.Callee, call.Arguments, argument)),
        _ => default,
    };

    // each name of the procedure, in any module, is a call that gives the parameters that change those of another one that moves: anything else the code
    // gives one is an object, or Nothing, which RDForms' parameter does not take, or a position in the legacy unit.
    private static bool IsGivenValues(Moving taker, IReadOnlyList<Moving> moving, IReadOnlyList<FormPortCode> readers)
        => taker.Changed is { Count: 0 } || readers.All(reader => reader.NamesOf(taker).All(name => reader.ArgumentsOf(name) is { } arguments
            && taker.Declared.Index().Where(each => taker.Changed.Contains(each.Item.Name)).All(each =>
                GivenTo(arguments, each.Index, each.Item.Name) is SimpleNameExpressionNode given && reader.ProcedureOf(given) is { } giver
                && moving.Any(other => ReferenceEquals(other.Procedure, giver) && other.Changed.Contains(given.IdentifierName)))));

    // the names of the procedure in the module, alone or after an object: each that is bound to it, and each bound to nothing that may be its object's.
    // In a function, its name with no argument is its result.
    private IEnumerable<ExpressionNode> NamesOf(Moving handler)
        => _names.Value[handler.Procedure.Name]
            .Where(name => handler.Procedure.MemberKind != MemberKind.Function || ArgumentsOf(name) is not null
                || !ReferenceEquals(ProcedureOf(name), handler.Procedure))
            .Select(name => IsMemberName(name) ? (ExpressionNode)_parents[name] : name)
            .Where(named => _bindings.Value(named) is { } binding ? binding == handler.Symbol?.SemanticId
                : named is MemberAccessExpressionNode access ? MayBeOfTheModule(ReceiverOf(access), handler.Reader) : ReferenceEquals(this, handler.Reader));

    // an object that nothing is known of may be one of the reader's module, which is the form or a class.
    private bool MayBeOfTheModule(ExpressionNode? receiver, FormPortCode reader)
        => reader._isForm ? MayBeOfTheForm(receiver)
            : receiver is null or InstanceExpressionNode ? ReferenceEquals(this, reader)
            : !IsOfAnotherClass(receiver) && NameOccurrences.SymbolOf(_context, new SemanticId(reader._module.Module)) is not VBStandardModuleSymbol;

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
        return _newLine.Value + string.Join(_newLine.Value, lines);
    }

    // what is left of a renamed handler's old name where the port cannot tell what it calls.
    private FormCodeWarning Renamed(string handler, HandlerMoves moves)
        => new(FormCodeEffect.Fails, "HandlerRenamed", handler, NewNameOf(handler, moves) ?? moves.OldNames[handler].Values.First());

    // the new name of a handler of the module; none for one of another module.
    private string? NewNameOf(string handler, HandlerMoves moves) => moves.OldNames.GetValueOrDefault(handler)?.GetValueOrDefault(_module.Module.AbsoluteUri);

    // a name bound to a handler the port renames, written in any module, and Me's member of its name in the handler's module: its new name. One bound to nothing
    // that may be the handler's object, or a handler's old name in a string or in an expression that is not analyzed, stays, with a warning.
    private FormCodeUse? RenamedUse(ExpressionNode node, SimpleNameExpressionNode name, ExpressionNode? receiver, HandlerMoves moves)
    {
        if (!moves.OldNames.ContainsKey(name.IdentifierName))
        {
            return null;
        }

        var newName = NewNameOf(name.IdentifierName, moves);
        if (_bindings.Value(node) is { } binding)
        {
            return moves.Renamed.TryGetValue(binding, out var renamed)
                ? new(name.SourceLocation.Uri, name.SourceLocation.Range, name.IdentifierName, [new(name.SourceLocation.Uri, name.SourceLocation.Range, "", "", renamed)])
                : null;
        }

        // Me's member of the name, in the handler's module, is the handler: no other member has its name.
        if (newName is not null && node is MemberAccessExpressionNode && receiver is InstanceExpressionNode)
        {
            return new(name.SourceLocation.Uri, name.SourceLocation.Range, name.IdentifierName, [new(name.SourceLocation.Uri, name.SourceLocation.Range, "", "", newName)]);
        }

        // an unqualified name that is bound to nothing in another module is not a procedure of the handler's.
        return (node is MemberAccessExpressionNode ? MayBeOfTheForm(receiver) : newName is not null)
            ? Use(name, name.IdentifierName, [], Renamed(name.IdentifierName, moves))
            : null;
    }
}
