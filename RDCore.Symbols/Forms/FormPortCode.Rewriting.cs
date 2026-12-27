using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;

namespace RDCore.Symbols;

// what the code of a VB6 form is rewritten to: its classes are RDForms', and its positions and sizes, which it goes on giving and reading in twips, are
// given and read in pixels.
internal sealed partial class FormPortCode
{
    private const string MoveMethod = "Move";
    private const string ScaleMethod = "Scale";
    private const string ShowMethod = "Show";
    private static readonly HashSet<string> Extents = new(StringComparer.OrdinalIgnoreCase) { "Left", "Top", "Width", "Height", MoveMethod };
    private static readonly HashSet<string> Scales
        = new(StringComparer.OrdinalIgnoreCase) { "ScaleMode", "ScaleLeft", "ScaleTop", "ScaleWidth", "ScaleHeight" };

    // what an object is known to be, whose position or size is converted.
    private enum Placed
    {
        Unknown,
        Form,
        Control,
    }

    // the reads that stand as they are written, the value of another length: a.Left = b.Left.
    private readonly HashSet<SyntaxNode> _copied = new(ReferenceEqualityComparer.Instance);

    // whether the module is the form's that is ported: its classes are written again.
    private bool _isPorted => _isForm && _lines.Length > 0;

    // the variables whose values are being asked for: one that is given itself, through a call that recurs, is given nothing else by it.
    private readonly HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);

    // a member, or a control named for its value; node is the whole access, and name the name it ends with.
    private FormCodeUse? MemberUse(ExpressionNode node, SimpleNameExpressionNode name, ExpressionNode? receiver)
    {
        if (!IsPortedMember(node, name.IdentifierName, receiver))
        {
            return IsPortedValue(node, name.IdentifierName, receiver)
                ? ValueUse(name, name.IdentifierName, isKnown: SymbolOf(node) is not null || (node is MemberAccessExpressionNode && IsTheForm(receiver)))
                : null;
        }

        // only VB6's lengths are converted, and one that is copied from another stands in any unit.
        var placed = PlacedOf(receiver);
        var edits = placed == Placed.Unknown || !Extents.Contains(name.IdentifierName) ? null : LengthEdits(node, name.IdentifierName, placed);
        if (edits is null || (edits.Count > 0 && _map.LegacyUnit != LegacyUnit.Twips))
        {
            return Use(name, name.IdentifierName, [], WarningOf(node, name.IdentifierName, receiver, ReadOf(node, name.IdentifierName)));
        }

        // the form's own lengths are twips in every scale, and one that is copied from another in the same scale stands. A control's in pixels are RDForms'.
        return placed == Placed.Form || edits.Count == 0 || _scale.Value == FormScale.Twips
            ? Use(name, name.IdentifierName, edits)
            : Use(name, name.IdentifierName, [],
                _scale.Value == FormScale.Pixels ? null : new FormCodeWarning(FormCodeEffect.AnotherResult, "Scale", name.IdentifierName));
    }

    // a call of Show that gives no style: a UserForm's is modal unless its designer's ShowModal is False, and an RDForms form's is modeless, as a VB6 form's is.
    private FormCodeUse? ShowUse(CallStatementNode call)
    {
        // Call Board.Show() gives one argument, which is left out.
        var empty = call.IsExplicitCall && call.Callee is IndexExpressionNode { Arguments: [] or [MissingArgumentNode] } index ? index : null;
        var callee = empty?.Callee ?? call.Callee;
        var (name, receiver) = callee switch
        {
            MemberAccessExpressionNode access => (access.Member, ReceiverOf(access)),
            SimpleNameExpressionNode simple => (simple, null),
            _ => default,
        };
        if (_map.Library == FormsPortMap.VB6.Library || _designer is { ShowModal: false } || !call.Arguments.IsEmpty || name is null
            || !string.Equals(name.IdentifierName, ShowMethod, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var style = ModalStyle(ScopeOf(call));
        if (_bindings.Value(callee) is null)
        {
            return MayBeOfTheForm(receiver) ? Use(name, name.IdentifierName, [], new(FormCodeEffect.AnotherResult, "ModalShow", style)) : null;
        }

        // a Show the form's own code declares is not the form object's.
        var end = callee.SourceLocation.Range.End;
        return SymbolOf(callee) is { } shown && IsAFormsMember(shown) && IsOfTheForm(shown)
            ? Use(name, name.IdentifierName, [new(call.SourceLocation.Uri, new SourceRange(end, call.Callee.SourceLocation.Range.End), "", "",
                call.IsExplicitCall ? $"({style})" : $" {style}")])
            : null;
    }

    // what a length that stays says. read is how the code reads it, null where it gives it a value.
    private FormCodeWarning LengthWarning(string name, string? read, bool isKnown)
    {
        var (unit, converted) = FormLengths.Converted(_map.LegacyUnit, read);
        var warning = _map.LegacyUnit == LegacyUnit.Twips && _scale.Value != FormScale.Twips
            ? new FormCodeWarning(FormCodeEffect.AnotherResult, "LengthInAScale", name, converted)
            : new FormCodeWarning(FormCodeEffect.AnotherResult, read is null ? "LengthGiven" : "LengthRead", name, unit, converted);
        return warning with { IsOfAnUnknownObject = !isKnown };
    }

    // how the code reads a length, as far as a name says it; null where the code gives the length a value, as each call of Move does.
    private string? ReadOf(ExpressionNode node, string name)
        => string.Equals(name, MoveMethod, StringComparison.OrdinalIgnoreCase)
            || (_parents[node] is AssignmentStatementNode assignment && ReferenceEquals(assignment.Target, node)) ? null : node switch
            {
                SimpleNameExpressionNode => name,
                MemberAccessExpressionNode { Owner: null } => $".{name}",
                MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner } => $"{owner.IdentifierName}.{name}",
                _ => FormPorter.Format("AValue"),
            };

    // none for what is not a Let of a length, a call of Move or a read.
    private IReadOnlyList<FormCodeEdit>? LengthEdits(ExpressionNode node, string member, Placed of)
    {
        if (string.Equals(member, MoveMethod, StringComparison.OrdinalIgnoreCase))
        {
            return ArgumentsOf(node) is { } arguments
                ? [.. arguments.Take(4).Where(argument => argument is not MissingArgumentNode)
                    .SelectMany(argument => Given(argument is NamedArgumentNode named ? named.Value : argument, of))]
                : null;
        }

        return _parents[node] switch
        {
            AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let when ReferenceEquals(let.Target, node)
                => Given(let.Value, of),
            AssignmentStatementNode assignment when ReferenceEquals(assignment.Target, node) => null,
            _ => _copied.Contains(node) ? [] : [FormLengths.Read(node.SourceLocation)],
        };
    }

    // a value given to a length; one that is a length of the form too, in the same scale, stands, and is not read in twips.
    private IReadOnlyList<FormCodeEdit> Given(ExpressionNode value, Placed target)
    {
        var (name, receiver) = value switch
        {
            MemberAccessExpressionNode access => (access.Member, ReceiverOf(access)),
            SimpleNameExpressionNode simple => (simple, null),
            _ => default,
        };
        if (name is not null && !string.Equals(name.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase) && Extents.Contains(name.IdentifierName)
            && IsPortedMember(value, name.IdentifierName, receiver) && PlacedOf(receiver) is var source and not Placed.Unknown
            && (source == target || _scale.Value == FormScale.Twips))
        {
            _copied.Add(value);
            return [];
        }

        return FormLengths.Given(value);
    }

    // the arguments of a call whose callee the node is, written after it or in parentheses; none when it is not a call's.
    private ImmutableArray<ExpressionNode>? ArgumentsOf(SyntaxNode node) => _parents[node] switch
    {
        CallStatementNode call when ReferenceEquals(call.Callee, node) => call.Arguments,
        IndexExpressionNode call when ReferenceEquals(call.Callee, node) => call.Arguments,
        _ => null,
    };

    // what the object of a member is; none is the module's own.
    private Placed PlacedOf(ExpressionNode? receiver)
    {
        if (receiver is null or InstanceExpressionNode)
        {
            return _isForm ? Placed.Form : Placed.Unknown;
        }

        if (receiver is DictionaryAccessExpressionNode keyed)
        {
            return IsTheForm(ReceiverOf(keyed)) && IsControlName(keyed.Member.IdentifierName) ? Placed.Control : Placed.Unknown;
        }

        // Controls(0), and what Controls.Add gives.
        if (receiver is IndexExpressionNode { Callee: var callee })
        {
            var collection = callee is MemberAccessExpressionNode { Member.IdentifierName: var called } made
                && string.Equals(called, AddMethod, StringComparison.OrdinalIgnoreCase) ? ReceiverOf(made) : callee;
            if (collection is not null && IsControls(collection))
            {
                return IsTheForm(OwnerOf(collection)) ? Placed.Control : Placed.Unknown;
            }
        }

        receiver = CalleeOf(receiver);

        var symbol = SymbolOf(receiver);
        if (symbol is VBClassModuleSymbol or VBPredeclaredInstanceSymbol)
        {
            return IsTheForm(symbol) ? Placed.Form : Placed.Unknown;
        }

        if (symbol is not null && symbol.GetProperty(SymbolProperties.DesignerControl))
        {
            return IsOfTheForm(symbol) ? Placed.Control : Placed.Unknown;
        }

        // a member of the form, or of a control of it, that gives an object of the library: ActiveControl, a control's Container.
        if (symbol is not null && IsAFormsMember(symbol))
        {
            return IsOfTheForm(symbol) ? Placed.Control : Placed.Unknown;
        }

        if (symbol is not null && IsOfLibrary(symbol))
        {
            return receiver is MemberAccessExpressionNode given ? PlacedOf(ReceiverOf(given)) == Placed.Unknown ? Placed.Unknown : Placed.Control
                : _isForm ? Placed.Control : Placed.Unknown;
        }

        return (symbol as ITypedSymbol)?.ResolvedType switch
        {
            VBClassType { Symbol: var type } when type.Uri.AbsoluteUri == _form.AbsoluteUri => Placed.Form,
            // the port declares it as RDForms' class in the form's module, which takes no object of another library.
            VBClassType { Symbol: var type } when _isPorted && IsOfLibrary(type) && _map.TypeOf(type.Name) is not null
                => type.Name == "Form" ? Placed.Form : Placed.Control,
            _ when _isForm && receiver is SimpleNameExpressionNode variable && symbol is VBLocalVariableSymbol or VBParameterSymbol
                && IsGivenTheFormsObjects(variable, symbol) => Placed.Control,
            _ => Placed.Unknown,
        };
    }

    // a variable of another form's module, declared as a class of the library, that is only ever given that form's objects.
    private bool IsOfItsOwnForm(AsTypeExpressionNode type)
        => _own is not null && (_parents[type] switch
        {
            VariableDeclarationNode variable => variable.Name,
            ParameterDeclarationNode parameter => parameter.Name,
            _ => null,
        }) is { } declared && ProcedureOf(type) is { } procedure
            && procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
                .Where(name => string.Equals(name.IdentifierName, declared, StringComparison.OrdinalIgnoreCase) && !IsMemberName(name))
                .All(name => _own.PlacedOf(name) != Placed.Unknown);

    private bool IsTheForm(Symbol symbol) => symbol switch
    {
        VBPredeclaredInstanceSymbol { ClassModule: var type } => type.Uri.AbsoluteUri == _form.AbsoluteUri,
        _ => symbol.Uri.AbsoluteUri == _form.AbsoluteUri,
    };

    private bool IsTheForm(ExpressionNode? owner) => PlacedOf(owner) == Placed.Form;

    private bool IsControlName(string name)
        => (_designer?.AllControls() ?? []).Any(control => string.Equals(control.Name, name, StringComparison.OrdinalIgnoreCase));

    private ExpressionNode? OwnerOf(ExpressionNode member) => member is MemberAccessExpressionNode access ? ReceiverOf(access) : null;

    // an Object, a Variant or a Control of a procedure of the form's module, which is only ever given objects of the form: by each Set of it, by the
    // collection it goes through, and, for a parameter, by each call of a procedure that only this module calls.
    private bool IsGivenTheFormsObjects(SimpleNameExpressionNode use, Symbol variable)
    {
        if (ProcedureOf(use) is not { } procedure)
        {
            return false;
        }

        if (!_asked.Add(variable.Uri.AbsoluteUri))
        {
            return true;
        }

        try
        {
            var uses = procedure.WrittenDescendants().OfType<SimpleNameExpressionNode>()
                .Where(name => string.Equals(name.IdentifierName, use.IdentifierName, StringComparison.OrdinalIgnoreCase) && !IsMemberName(name)).ToList();
            return uses.All(name => SymbolOf(name)?.SemanticId == variable.SemanticId && KeepsTheFormsObjects(name))
                && (variable is not VBParameterSymbol || IsCalledWithTheFormsObjects(procedure, use.IdentifierName));
        }
        finally
        {
            _asked.Remove(variable.Uri.AbsoluteUri);
        }
    }

    // a use of the variable that gives it nothing, or gives it an object of the form.
    private bool KeepsTheFormsObjects(SimpleNameExpressionNode name) => _parents[name] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode or TypeOfIsExpressionNode => true,
        VBBinaryOperatorExpressionNode { Token: Tokens.CompareIsOp } => true,
        AssignmentStatementNode { Kind: AssignmentKind.Set } set => !ReferenceEquals(set.Target, name) || PlacedOf(set.Value) != Placed.Unknown,
        ForEachStatementNode each => ReferenceEquals(each.ControlExpression, name) && IsControls(each.CollectionExpression) && IsTheForm(OwnerOf(each.CollectionExpression)),
        CallStatementNode call => IsGivenByValue(call.Callee, call.Arguments, name),
        IndexExpressionNode call => IsGivenByValue(call.Callee, call.Arguments, name),
        _ => false,
    };

    // an argument of a procedure of the module, or of a library's, that cannot give the variable another object.
    private bool IsGivenByValue(ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, SimpleNameExpressionNode name)
        => ParameterOf(callee, arguments, name)?.ParameterKind == ParameterKind.ExplicitByVal;

    // the parameter an argument is given to by its place; none where the callee is not known.
    private VBParameterSymbol? ParameterOf(ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, SyntaxNode given)
    {
        var at = arguments.ToList().FindIndex(argument => ReferenceEquals(argument, given));
        ImmutableArray<VBParameterSymbol> parameters = SymbolOf(callee) switch
        {
            VBProcedureMemberSymbol called => called.Parameters,
            VBReturningMemberSymbol called => called.Parameters,
            _ => [],
        };
        // a class's member starts with its implicit Me, which no call writes.
        return at < 0 ? null : parameters.Where(parameter => !parameter.IsImplicitMe).ElementAtOrDefault(at);
    }

    private bool IsCalledWithTheFormsObjects(MemberDeclarationNode procedure, string parameter)
    {
        var parameters = procedure.HeaderChildren.OfType<ParameterDeclarationNode>().ToList();
        var position = parameters.FindIndex(declared => string.Equals(declared.Name, parameter, StringComparison.OrdinalIgnoreCase));

        // a name with an underscore may be an event's handler, or an interface's member, which others call.
        if (position < 0 || parameters[position].ParameterKind != ParameterKind.ExplicitByVal || procedure.AccessModifier != AccessModifier.Private
            || procedure.Name.Contains('_'))
        {
            return false;
        }

        var calls = _module.Syntax.WrittenDescendants().OfType<ExpressionNode>().Where(node => node switch
        {
            SimpleNameExpressionNode name => !IsMemberName(name) && string.Equals(name.IdentifierName, procedure.Name, StringComparison.OrdinalIgnoreCase),
            MemberAccessExpressionNode access => access.Owner is InstanceExpressionNode
                && string.Equals(access.Member.IdentifierName, procedure.Name, StringComparison.OrdinalIgnoreCase),
            _ => false,
        }).ToList();
        return calls.Count > 0 && calls.All(call => ArgumentsOf(call) is { } arguments && GivenTo(arguments, position, parameter) is { } given
            && PlacedOf(given) != Placed.Unknown);
    }

    private static ExpressionNode? GivenTo(ImmutableArray<ExpressionNode> arguments, int position, string parameter)
        => arguments.OfType<NamedArgumentNode>().FirstOrDefault(named => string.Equals(named.Name, parameter, StringComparison.OrdinalIgnoreCase)) is { } named
            ? named.Value
            : position < arguments.Length && arguments[position] is not (NamedArgumentNode or MissingArgumentNode) ? arguments[position] : null;

    private MemberDeclarationNode? ProcedureOf(SyntaxNode node)
    {
        while (_parents.TryGetValue(node, out var outer))
        {
            if (outer is MemberDeclarationNode procedure && procedure.MemberKind.IsProcedure())
            {
                return procedure;
            }

            node = outer;
        }

        return null;
    }

    // what gives the form, or what may be a container of it, another scale: it changes the unit of the lengths of the controls there.
    private bool ChangesTheScale()
        => _module.Syntax.WrittenDescendants().Any(node => node switch
        {
            GraphicsMethodStatementNode drawn
                => string.Equals(drawn.Token, ScaleMethod, StringComparison.OrdinalIgnoreCase) && (_isForm || !IsOfAnotherForm(drawn.Target)),
            MemberAccessExpressionNode access => ChangesTheScale(access, access.Member.IdentifierName, ReceiverOf(access)),
            SimpleNameExpressionNode name when !IsMemberName(name) => ChangesTheScale(name, name.IdentifierName, receiver: null),
            _ => false,
        });

    private bool ChangesTheScale(ExpressionNode node, string name, ExpressionNode? receiver)
    {
        if (!(Scales.Contains(name) && _parents[node] is AssignmentStatementNode let && ReferenceEquals(let.Target, node))
            && !string.Equals(name, ScaleMethod, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return SymbolOf(node) is { } own && IsAFormsMember(own)
            ? IsOfTheForm(own)
            : (SymbolOf(node) is not { } member || IsOfLibrary(member)) && (_isForm || !IsOfAnotherForm(receiver));
    }

    // the literal is the ProgID of a control that Controls.Add makes: on what.
    private bool IsAdded(LiteralExpressionNode progId, out ExpressionNode? owner)
    {
        owner = null;
        var argument = _parents[progId] is NamedArgumentNode named ? named : (ExpressionNode)progId;
        var (callee, arguments) = _parents[argument] switch
        {
            CallStatementNode call => (call.Callee, call.Arguments),
            IndexExpressionNode call => (call.Callee, call.Arguments),
            _ => default,
        };
        if (callee is MemberAccessExpressionNode added && ReferenceEquals(arguments[0], argument)
            && string.Equals(added.Member.IdentifierName, AddMethod, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(added) is { } collection && IsControls(collection))
        {
            owner = OwnerOf(collection);
            return true;
        }

        return false;
    }

    // the class's name in RDForms, where the form's file writes it on one line; elsewhere a class may be another form's control's.
    private IReadOnlyList<FormCodeEdit>? TypeEdits(SyntaxNode written, string name)
    {
        var range = written.SourceLocation.Range;
        if (!_isForm || _map.LegacyUnit != LegacyUnit.Twips || range.Start.Line != range.End.Line || range.Start.Line >= _lines.Length
            || _map.TypeOf(name) is not { Kind: TypePortKind.Class } type)
        {
            return null;
        }

        var line = _lines[range.Start.Line];
        var found = Regex.Match(line[range.Start.Character..Math.Min(range.End.Character, line.Length)],
            $@"\b(?:{Regex.Escape(_map.Library)}\s*\.\s*)?{Regex.Escape(name)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);
        if (!found.Success)
        {
            return null;
        }

        var start = range.Start.Character + found.Index;
        return [new(written.SourceLocation.Uri, new SourceRange(range.Start.Line, start, range.Start.Line, start + found.Length), "", "", type.RDFormsName)];
    }
}

// how a length in twips is written for RDForms, whose lengths are Doubles, in pixels: the one place that says so.
internal static class FormLengths
{
    private const int TwipsPerPixel = 15;
    private const int TwipsPerPoint = 20;

    // the form's unit, and the code that converts a length the code reads as read, or, where it is null, a value the code gives one. 72 points are 96 pixels.
    public static (string Unit, string Converted) Converted(LegacyUnit unit, string? read) => unit == LegacyUnit.Twips
        ? ("twips", read is null ? $"{FormPorter.Format("AValue")} / {TwipsPerPixel}" : $"{read} * {TwipsPerPixel}")
        : ("points", read is null ? $"{FormPorter.Format("AValue")} * 4 / 3" : $"{read} * 3 / 4");

    // a position of the mouse, which RDForms gives in twips, in points: a Single divided by an Integer is a Single, as the position is.
    public static FormCodeEdit Position(SourceLocation position, bool isOperand) => isOperand
        ? new(position.Uri, position.Range, "(", $" / {TwipsPerPoint})")
        : new(position.Uri, position.Range, "", $" / {TwipsPerPoint}");

    // a Single, as VB6's is, of the product: a whole number of twips reads as it was given.
    public static FormCodeEdit Read(SourceLocation length) => new(length.Uri, length.Range, "CSng(", $" * {TwipsPerPixel})");

    public static IReadOnlyList<FormCodeEdit> Given(ExpressionNode value)
    {
        FormCodeEdit Edit(ExpressionNode at, string before, string after, string? instead = null)
            => new(at.SourceLocation.Uri, at.SourceLocation.Range, before, after, instead);

        switch (value)
        {
            case LiteralExpressionNode when WholeOf(value) is { } twips && twips % 3 == 0:
                return [Edit(value, "", "", (twips / TwipsPerPixel).ToString(CultureInfo.InvariantCulture))];

            // never a division of a division: the divisor takes the factor.
            case VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor } when WholeOf(divisor) is { } whole:
                return [Edit(divisor, "", "", (whole * TwipsPerPixel).ToString(CultureInfo.InvariantCulture))];

            // a Double factor, so that the product of two Integers does not overflow.
            case VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor }:
                return [IsOperation(divisor) ? Edit(divisor, "((", $") * {TwipsPerPixel}#)") : Edit(divisor, "(", $" * {TwipsPerPixel}#)")];

            default:
                return [IsOperation(value) && value is not VBBinaryOperatorExpressionNode { Token: Tokens.MultiplicationOp }
                    ? Edit(value, "(", $") / {TwipsPerPixel}")
                    : Edit(value, "", $" / {TwipsPerPixel}")];
        }
    }

    private static bool IsOperation(ExpressionNode value) => value is VBOperatorExpression or TypeOfIsExpressionNode or NewExpressionNode;

    private static decimal? WholeOf(ExpressionNode value) => (value as LiteralExpressionNode)?.StaticValue switch
    {
        VBIntegerValue { Value: var number } => number,
        VBLongValue { Value: var number } => number,
        _ => null,
    };
}

// the edits of each document, by its address. Those that meet at a position are written as the code nests: what opens an outer expression before what opens
// the one in it, and what closes the inner one first.
internal static class FormCodeEdits
{
    public static IReadOnlyDictionary<string, IReadOnlyList<TextEdit>> Of(IEnumerable<FormCodeEdit> edits)
        => edits.GroupBy(edit => edit.Document.AbsoluteUri).ToDictionary(
            file => file.Key, file => (IReadOnlyList<TextEdit>)[.. EditsOf([.. file])]);

    private static IEnumerable<TextEdit> EditsOf(IReadOnlyList<FormCodeEdit> edits)
    {
        var nested = edits.OrderBy(edit => edit.Range.Start).ThenByDescending(edit => edit.Range.End).ToList();
        var written = new SortedDictionary<SourcePosition, string>();
        foreach (var edit in nested.Where(edit => edit.Instead is null).Reverse())
        {
            written[edit.Range.End] = written.GetValueOrDefault(edit.Range.End, "") + edit.After;
        }

        foreach (var edit in nested.Where(edit => edit.Instead is null))
        {
            written[edit.Range.Start] = written.GetValueOrDefault(edit.Range.Start, "") + edit.Before;
        }

        return written.Where(at => at.Value.Length > 0).Select(at => EditOf(new SourceRange(at.Key, at.Key), at.Value))
            .Concat(nested.Where(edit => edit.Instead is not null).Select(edit => EditOf(edit.Range, edit.Instead!)));
    }

    private static TextEdit EditOf(SourceRange range, string text) => new()
    {
        Range = new(range.Start.Line, range.Start.Character, range.End.Line, range.End.Character),
        NewText = text,
    };
}
