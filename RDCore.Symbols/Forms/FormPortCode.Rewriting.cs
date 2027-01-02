using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Libraries;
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
using ComponentClasses = RDCore.Forms.Model.ComponentClasses;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;
using Units = RDCore.Forms.Model.Units;

namespace RDCore.Symbols;

// what the code of a form is rewritten to: its classes and members have RDForms' names, the values it gives them are RDForms', and the positions and sizes of
// a form, which its code goes on giving and reading in twips or in points, are given and read in pixels.
internal sealed partial class FormPortCode
{
    private const string MoveMethod = "Move";
    private const string ScaleMethod = "Scale";
    private const string ScaleModeMember = "ScaleMode";
    private const string ShowMethod = "Show";
    private const string ParentMember = "Parent";

    // vbTwips, the scale VB6 makes a form and a PictureBox with.
    private const string VB6ScaleMode = "1";
    private static readonly HashSet<string> Scales
        = new(StringComparer.OrdinalIgnoreCase) { ScaleModeMember, "ScaleLeft", "ScaleTop", "ScaleWidth", "ScaleHeight" };

    // what an object is known to be, whose position or size is converted.
    private enum Placed
    {
        Unknown,
        Form,
        Control,
    }

    // the reads that stand as they are written, the value of another length: a.Left = b.Left.
    private readonly HashSet<SyntaxNode> _copied = new(ReferenceEqualityComparer.Instance);

    // the variables whose values are being asked for: one that is given itself, through a call that recurs, is given nothing else by it.
    private readonly HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);

    // a member, or a control named for its value; node is the whole access, and name the name it ends with.
    private FormCodeUse? MemberUse(ExpressionNode node, SimpleNameExpressionNode name, ExpressionNode? receiver)
    {
        if (!IsPortedMember(node, name.IdentifierName, receiver))
        {
            return IsPortedValue(node, name.IdentifierName, receiver)
                ? ValueUse(node, name, name.IdentifierName, _valued[name.IdentifierName], receiver,
                    isKnown: SymbolOf(node) is not null || (node is MemberAccessExpressionNode && IsTheForm(receiver)))
                : ValueUseOfAVariable(node, name);
        }

        if (PortEdits(node, name, receiver) is { } ported)
        {
            return Use(name, name.IdentifierName, ported);
        }

        var placed = PlacedOf(receiver);
        var edits = placed == Placed.Unknown || !IsALength(node, name.IdentifierName, receiver) ? null : LengthEdits(node, name.IdentifierName, placed);
        if (edits is null)
        {
            // what is made of it and of the screen alone has its one warning at the screen.
            if (placed == Placed.Unknown && WithAnyFormIn(node) is not null)
            {
                return null;
            }

            return Use(name, name.IdentifierName, [], WarningOf(node, name.IdentifierName, receiver, ReadOf(node, name.IdentifierName)));
        }

        // the form's own lengths are in the library's unit in every scale, as the ends of a Line in a Frame are, and one that is copied from another in the
        // same scale stands. A control's in pixels are RDForms'.
        var scale = IsOfAClassWrittenAgain(receiver) && !IsOnlyGivenTheFormsObjects(receiver) ? _project.Scale.Value : _scale.Value;
        return placed == Placed.Form || edits.Count == 0 || _ends.Contains(name.IdentifierName) || scale == FormScale.Twips
            ? Use(name, name.IdentifierName, edits)
            : Use(name, name.IdentifierName, [],
                scale == FormScale.Pixels ? null : new FormCodeWarning(FormCodeEffect.AnotherResult, "Scale", name.IdentifierName));
    }

    // the new name of a member, and the values the code gives it or compares it with where its values are others: what else the code does with them is not
    // known. The inside of a UserForm, which VBA only reads, is its scale in RDForms, in pixels.
    private IReadOnlyList<FormCodeEdit>? PortEdits(ExpressionNode node, SimpleNameExpressionNode name, ExpressionNode? receiver)
    {
        if (RowOf(node, name.IdentifierName, receiver) is not { } row)
        {
            return null;
        }

        var edits = new List<FormCodeEdit>();
        if (row.IsRenamed)
        {
            edits.Add(new(name.SourceLocation.Uri, name.SourceLocation.Range, "", "", row.RDFormsName));
        }

        if (row.Unit == PortUnit.ScaleLength)
        {
            edits.Add(FormLengths.Read(_map.LegacyUnit, node.SourceLocation));
        }

        if (row.Value is { } values)
        {
            if (ValueEdits(node, values) is not { } written)
            {
                return null;
            }

            edits.AddRange(written);
        }

        return row.IsRenamed || row.Value is not null ? edits : null;
    }

    // the map's row of a member that is written again, a length apart; none where the map has no one name for it, or where its object is not shown to be the
    // form's.
    private MemberPort? RowOf(ExpressionNode node, string name, ExpressionNode? receiver)
    {
        var binding = _bindings.Value(node);
        var isTheFormsOwn = binding is { } own && !_described.Contains(own);
        string?[] classes = binding is null && PlacedOf(receiver) != Placed.Control ? [] : ClassesOf(node, name, receiver);
        return (classes is [null] ? RowOfEachClass(name) : classes is [{ } first, ..] ? _map.MemberOf(first, name) : null)
                is not { Unit: PortUnit.None or PortUnit.ScaleLength, Diagnostic: null } row
            || classes.Any(of => of is not null && (_map.MemberOf(of, name)?.RDFormsName != row.RDFormsName || IsMissing(row, of)))
            || (isTheFormsOwn ? row.IsRenamed && IsHiddenInTheForm(row.RDFormsName, node) : !IsShownToBeTheForms(receiver))
            ? null
            : row;
    }

    // the row of a member of a control whose class nothing says, as one declared As Control: each class of the library that has the member ports it so.
    private MemberPort? RowOfEachClass(string name)
    {
        var rows = _map.Members.Where(port => string.Equals(port.LegacyName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return rows is [var first, ..]
            && rows.All(port => port.RDFormsName == first.RDFormsName && port.Unit == first.Unit && port.Diagnostic is null
                && HasTheSameValues(port.Value, first.Value) && !IsMissing(port, port.LegacyClass))
            && RDFormsLibraries.Instance.TryGet(_map.Library, out var library)
            && library.Classes.Where(declared => _map.TypeOf(declared.Name) is { Kind: TypePortKind.Class }
                    && declared.Members.Any(member => !member.IsAddition && string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)))
                .All(declared => _map.MemberOf(declared.Name, name) is not null)
            ? first : null;
    }

    private static bool HasTheSameValues(ValuePort? one, ValuePort? other)
        => one is null || other is null ? one is null && other is null
            : one.Values.Count == other.Values.Count
                && one.Values.All(value => other.Convert(value.Key) is { IsConvertible: true, Value: var same } && Equals(same, value.Value));

    // the classes a member may be of; null for one that nothing says. A member that a control has of the extender, such as ControlTipText, is bound to nothing:
    // the class of its object says what it is.
    private string?[] ClassesOf(ExpressionNode node, string name, ExpressionNode? receiver)
        => _bindings.Value(node) is { } binding ? _described.Contains(binding) ? [.. PortedClassesOf(binding, name)] : [FormClass]
            : [receiver is null ? FormClass : ClassOf(receiver)];

    // a member that is a length whichever class it is of, and that RDForms has under its name.
    private bool IsALength(ExpressionNode node, string name, ExpressionNode? receiver)
        => (!_ends.Contains(name) || IsAFramedLine(receiver) == true) && ClassesOf(node, name, receiver).All(of => of is null
            ? _map.Members.Where(row => string.Equals(row.LegacyName, name, StringComparison.OrdinalIgnoreCase)).All(row => IsALength(row, row.LegacyClass))
            : _map.MemberOf(of, name) is { } row && IsALength(row, of));

    private bool IsALength(MemberPort row, string of)
        => row is { Unit: PortUnit.Length or PortUnit.ContainerLength or PortUnit.ContainerScaleLength, IsRenamed: false } && !IsMissing(row, of);

    // the Parent of an object that may be a control of the form: the form in VB6, and what holds the control directly in RDForms. It is the object the control is
    // written after, or Me; where neither is there to write, or the object is not shown to be a control the designer declares, the line stays, with a warning.
    private FormCodeUse? ParentUse(MemberAccessExpressionNode node)
    {
        if (_map.Library != FormsPortMap.VB6.Library || !string.Equals(node.Member.IdentifierName, ParentMember, StringComparison.OrdinalIgnoreCase)
            || ReceiverOf(node) is not { } receiver || PlacedOf(receiver) == Placed.Form || !MayBeOfTheForm(receiver)
            || (_bindings.Value(node) is { } binding && !_described[binding].Any(each => PortedClassOf(each.Class) is not null)))
        {
            return null;
        }

        return IsAParentOfAControl(node) && FormEdit(node, receiver) is { } edit
            ? Use(node.Member, node.Member.IdentifierName, [edit])
            : Use(node.Member, node.Member.IdentifierName, [],
                OfAnObject(new(FormCodeEffect.AnotherResult, "Parent") { IsOfAnUnknownObject = PlacedOf(receiver) == Placed.Unknown }, receiver,
                    isKnown: PlacedOf(receiver) != Placed.Unknown));
    }

    private bool IsAParentOfAControl(MemberAccessExpressionNode node)
        => _map.Library == FormsPortMap.VB6.Library && string.Equals(node.Member.IdentifierName, ParentMember, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(node) is { } control && SymbolOf(CalleeOf(control)) is { } symbol
            && symbol.GetProperty(SymbolProperties.DesignerControl) && IsOfTheForm(symbol);

    private FormCodeEdit? FormEdit(MemberAccessExpressionNode parent, ExpressionNode control)
    {
        // an index that is computed is not dropped: the code in it runs, and may be rewritten. Neither is a line of the module.
        var (place, range) = (parent.SourceLocation.Uri, parent.SourceLocation.Range);
        if (range.Start.Line != range.End.Line || (control is IndexExpressionNode element && !element.Arguments.All(index => index is LiteralExpressionNode
            || (index is SimpleNameExpressionNode name && SymbolOf(name) is VBLocalVariableSymbol or VBParameterSymbol))))
        {
            return null;
        }

        return (CalleeOf(control), parent.Owner) switch
        {
            (MemberAccessExpressionNode { Owner: { } owner }, not null) => new(place, new SourceRange(owner.SourceLocation.Range.End, range.End), "", "", ""),
            (MemberAccessExpressionNode access, _) when ReceiverOf(access) is InstanceExpressionNode => new(place, range, "", "", Tokens.Me),
            (SimpleNameExpressionNode, _) when _isForm => new(place, range, "", "", Tokens.Me),
            _ => null,
        };
    }

    // the object is the form or a control of it, and is not reached through an object of the library's own, as Screen gives any form's.
    private bool IsShownToBeTheForms(ExpressionNode? receiver)
    {
        if (receiver is null || PlacedOf(receiver) == Placed.Unknown)
        {
            return false;
        }

        var root = receiver;
        while (root switch
        {
            IndexExpressionNode index => index.Callee,
            MemberAccessExpressionNode access => ReceiverOf(access),
            DictionaryAccessExpressionNode keyed => ReceiverOf(keyed),
            _ => null,
        } is { } outer)
        {
            root = outer;
        }

        return SymbolOf(root) is not { } symbol || !IsOfLibrary(symbol);
    }

    // the new name of a member of the form's own is one the code already has: a declaration of the form's module, or, where the name is written alone, of the
    // procedure.
    private bool IsHiddenInTheForm(string name, ExpressionNode node)
        => (_context.ScopeTree.TryGetScope(_form, out var form) && form.DeclaredAs(name).Any(declared => !IsAFormsMember(declared)))
            || (node is SimpleNameExpressionNode && NameOccurrences.ScopeOf(_context, _module, node.SourceLocation.Range.Start).DeclaredAs(name).Any());

    // the values the code gives a member, or a control named for its value, or compares it with, as RDForms has them; none where the code does anything else
    // with it, or where one of them is not known. A member may be read only where RDForms has a value for each of its library's: a Label designed raised, which
    // RDForms has no value for, would be read as sunken.
    private IReadOnlyList<FormCodeEdit>? ValueEdits(SyntaxNode node, ValuePort values)
    {
        var used = ElementOf(node);
        return _parents[used] switch
        {
            AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let when ReferenceEquals(let.Target, used)
                => EditsBeside(let.Value, values),
            _ when !HasEachValue(values) => null,
            AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let => HasTheValuesOf(let.Target, values) ? [] : null,
            VBBinaryOperatorExpressionNode { Token: Tokens.CompareEqualOp or Tokens.CompareNotEqualOp } comparison
                => EditsBeside(ReferenceEquals(comparison.Left, used) ? comparison.Right : comparison.Left, values),
            SelectCaseStatementNode select => CaseEdits(select, values),
            _ => null,
        };
    }

    // a value beside a member; another member of the same values, which is ported too, stands.
    private IReadOnlyList<FormCodeEdit>? EditsBeside(ExpressionNode value, ValuePort values)
        => ValueEdit(value, values) is { } edit ? [edit] : HasEachValue(values) && HasTheValuesOf(value, values) ? [] : null;

    // each value of each Case; none where one of them is a range, an order or a value that is not known.
    private IReadOnlyList<FormCodeEdit>? CaseEdits(SelectCaseStatementNode select, ValuePort values)
    {
        var edits = select.CaseExpressionBlocks.SelectMany(block => block.RangeClauses).Select(clause => clause switch
        {
            CaseValueRangeClauseNode one => ValueEdit(one.Value, values),
            CaseComparisonRangeClauseNode { ComparisonOperator: Tokens.CompareEqualOp or Tokens.CompareNotEqualOp } one => ValueEdit(one.Value, values),
            _ => null,
        }).ToList();
        return edits.All(edit => edit is not null) ? [.. edits.Select(edit => edit!.Value)] : null;
    }

    // the library declares an enumeration of the member's values, and the map has each of its constants.
    private bool HasEachValue(ValuePort values)
        => RDFormsLibraries.Instance.TryGet(_map.Library, out var library)
            && library.Enums.Any(declared => declared.Members.All(member => values.Constants.ContainsKey(member.Name)));

    // a member that is written again too, whose values are the same ones, in its library and in RDForms, and each of them known.
    private bool HasTheValuesOf(ExpressionNode value, ValuePort values)
    {
        var (name, receiver) = MemberNameOf(value);
        return name is not null && IsPortedMember(value, name.IdentifierName, receiver) && RowOf(value, name.IdentifierName, receiver)?.Value is { } others
            && HasEachValue(others)
            && others.Values.Count == values.Values.Count && others.Values.All(other => Equals(values.Convert(other.Key).Value, other.Value));
    }

    // the name an access ends with, and the object it is of; none for what is not a name.
    private (SimpleNameExpressionNode? Name, ExpressionNode? Receiver) MemberNameOf(ExpressionNode node) => node switch
    {
        MemberAccessExpressionNode access => (access.Member, ReceiverOf(access)),
        SimpleNameExpressionNode simple => (simple, null),
        _ => default,
    };

    // what a literal or a constant of the library is with RDForms; none for any other value.
    private FormCodeEdit? ValueEdit(ExpressionNode given, ValuePort values)
    {
        string? Converted(object legacy) => values.Convert(legacy) is { IsConvertible: true, Value: { } value } ? Written(value) : null;
        var written = given switch
        {
            LiteralExpressionNode { StaticValue: VBBooleanValue flag } => Converted(flag.Value.StoredValue != 0),
            LiteralExpressionNode literal when FormLengths.WholeOf(literal) is { } number => Converted(number),
            SimpleNameExpressionNode constant when IsOfALibrary(constant) => values.Constants.GetValueOrDefault(constant.IdentifierName),
            MemberAccessExpressionNode constant when IsOfALibrary(constant) => values.Constants.GetValueOrDefault(constant.Member.IdentifierName),
            _ => null,
        };
        return written is null ? null : new(given.SourceLocation.Uri, given.SourceLocation.Range, "", "", written);
    }

    // the name is bound, and to nothing a module of the project declares.
    private bool IsOfALibrary(ExpressionNode name)
        => _bindings.Value(name) is { } binding
            && NameOccurrences.ModuleOf(binding.Uri).AbsoluteUri is var declaring && _context.Modules.All(module => module.Module.AbsoluteUri != declaring);

    // a call of Show that gives no style: a UserForm's is modal unless its designer's ShowModal is False, and an RDForms form's is modeless, as a VB6 form's is.
    private FormCodeUse? ShowUse(CallStatementNode call)
    {
        // Call Board.Show() gives one argument, which is left out.
        var empty = call.IsExplicitCall && call.Callee is IndexExpressionNode { Arguments: [] or [MissingArgumentNode] } index ? index : null;
        var callee = empty?.Callee ?? call.Callee;
        var (name, receiver) = MemberNameOf(callee);
        if (_map.Library == FormsPortMap.VB6.Library || _designer is { ShowModal: false } || !call.Arguments.IsEmpty || name is null
            || !string.Equals(name.IdentifierName, ShowMethod, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var style = ModalStyle(ScopeOf(call));
        if (_bindings.Value(callee) is null)
        {
            return MayBeOfTheForm(receiver)
                ? Use(name, name.IdentifierName, [], OfAnObject(new(FormCodeEffect.AnotherResult, "ModalShow", style), receiver, isKnown: false)) : null;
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
        var warning = _ends.Contains(name)
            ? new FormCodeWarning(FormCodeEffect.AnotherResult, "EndOfALine", name, converted)
            : _scale.Value != FormScale.Twips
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
                    .SelectMany(argument => Given(argument is NamedArgumentNode named ? named.Value : argument, member, of))]
                : null;
        }

        return _parents[node] switch
        {
            AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } let when ReferenceEquals(let.Target, node)
                => Given(let.Value, member, of),
            AssignmentStatementNode assignment when ReferenceEquals(assignment.Target, node) => null,
            _ => _copied.Contains(node) || Stands(node) ? [] : [FormLengths.Read(_map.LegacyUnit, node.SourceLocation)],
        };
    }

    // a value given to a length; one that is a length of the form too, in the same scale, stands, and is not converted. The end of a Line in a Frame is in
    // twips where the form gives its controls another scale.
    private IReadOnlyList<FormCodeEdit> Given(ExpressionNode value, string member, Placed target)
    {
        var (name, receiver) = MemberNameOf(value);
        if (name is not null && !string.Equals(name.IdentifierName, MoveMethod, StringComparison.OrdinalIgnoreCase)
            && IsPortedMember(value, name.IdentifierName, receiver) && PlacedOf(receiver) is var source and not Placed.Unknown
            && IsALength(value, name.IdentifierName, receiver) 
            && ((source == target && _ends.Contains(name.IdentifierName) == _ends.Contains(member)) || _scale.Value == FormScale.Twips))
        {
            _copied.Add(value);
            return [];
        }

        return Stands(value) ? [] : FormLengths.Given(_map.LegacyUnit, value);
    }

    // the arguments of a call whose callee the node is, written after it or in parentheses; none when it is not a call's.
    private ImmutableArray<ExpressionNode>? ArgumentsOf(SyntaxNode node) => _parents[node] switch
    {
        CallStatementNode call when ReferenceEquals(call.Callee, node) => call.Arguments,
        IndexExpressionNode call when ReferenceEquals(call.Callee, node) => call.Arguments,
        KeywordStatementNode raise when RaisedBy(raise) is var (raised, given) && ReferenceEquals(raised, node) => given,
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
                return IsOfControlsOfTheForm(collection) ? Placed.Control : Placed.Unknown;
            }
        }

        receiver = CalleeOf(receiver);
        if (receiver is MemberAccessExpressionNode parent && IsAParentOfAControl(parent))
        {
            return Placed.Form;
        }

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
            _ when IsWrittenAgain(symbol) => ClassTypeOf(symbol)!.Symbol.Name == FormClass ? Placed.Form : Placed.Control,
            _ when _isForm && receiver is SimpleNameExpressionNode variable && symbol is VBLocalVariableSymbol or VBParameterSymbol
                && IsGivenTheFormsObjects(variable.IdentifierName, symbol, ProcedureOf(variable)) => Placed.Control,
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
        }) is { } declared && ProcedureOf(type) is { } procedure && _own.HoldsTheFormsObjects(declared, procedure);

    private bool HoldsTheFormsObjects(string variable, SyntaxNode within) => OccurrencesOf(variable, within).All(name => PlacedOf(name) != Placed.Unknown);

    private bool IsTheForm(Symbol symbol) => symbol switch
    {
        VBPredeclaredInstanceSymbol { ClassModule: var type } => type.Uri.AbsoluteUri == _form.AbsoluteUri,
        _ => symbol.Uri.AbsoluteUri == _form.AbsoluteUri,
    };

    private bool IsTheForm(ExpressionNode? owner) => PlacedOf(owner) == Placed.Form;

    // the Controls of the form itself: a Frame or a Page of MSForms has one too, which RDForms' host does not answer.
    private bool IsOfControlsOfTheForm(ExpressionNode controls) => IsAVariableOfControls(controls) || IsTheForm(OwnerOf(controls));

    private bool MayBeControlsOfTheForm(ExpressionNode controls) => IsAVariableOfControls(controls) || MayBeOfTheForm(OwnerOf(controls));

    private bool IsControlName(string name)
        => ControlsNamed(name).Any();

    private ExpressionNode? OwnerOf(ExpressionNode member) => member is MemberAccessExpressionNode access ? ReceiverOf(access) : null;

    // a variable of a procedure of the form's module, or a private one of the module's, which is only ever given objects of the form: by each Set of it, by the
    // collection it goes through, and, for a parameter, by each call of a procedure that only this module calls. One declared As New makes its own object, and
    // a UserForm's own class WithEvents has events, such as QueryClose, that only the form's own handlers get: its handlers stay.
    // isOne says which objects count, in place of any of the form's.
    private bool IsGivenTheFormsObjects(string named, Symbol variable, MemberDeclarationNode? procedure, Func<ExpressionNode, bool>? isOne = null)
    {
        var isTheModules = variable is VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol
            && variable is VBReturningMemberSymbol { AccessModifier: AccessModifier.Private or AccessModifier.Implicit };
        if ((procedure is null && !isTheModules) || variable.GetProperty(SymbolProperties.AutoInstantiated)
            || (variable.GetProperty(SymbolProperties.WithEvents) && variable is ITypedSymbol { ResolvedType: VBClassType held }
                && held.Symbol.Name == FormClass))
        {
            return false;
        }

        if (!_asked.Add(variable.Uri.AbsoluteUri))
        {
            return true;
        }

        try
        {
            return OccurrencesOf(named, procedure ?? (SyntaxNode)_module.Syntax)
                    .All(name => SymbolOf(name)?.SemanticId == variable.SemanticId && KeepsTheFormsObjects(name, isOne))
                && (variable is not VBParameterSymbol || IsCalledWithTheFormsObjects(procedure!, named, isOne));
        }
        finally
        {
            _asked.Remove(variable.Uri.AbsoluteUri);
        }
    }

    // whether the object is a variable of the form's module that holds no other form's controls, whatever its class: their scale is this form's.
    private bool IsOnlyGivenTheFormsObjects(ExpressionNode? receiver) => IsOnlyGiven(receiver, isOne: null);

    private bool IsOnlyGiven(ExpressionNode? receiver, Func<ExpressionNode, bool>? isOne)
        => _isForm && receiver is SimpleNameExpressionNode { IdentifierName: var named } && SymbolOf(receiver) is { } variable
            && !(isOne is not null && variable.GetProperty(SymbolProperties.DesignerControl))
            && IsGivenTheFormsObjects(named, variable, variable is VBLocalVariableSymbol or VBParameterSymbol ? ProcedureOf(receiver) : null, isOne);

    // where a name is written, and not as a member's.
    private IEnumerable<SimpleNameExpressionNode> OccurrencesOf(string variable, SyntaxNode within)
        => within.WrittenDescendants().OfType<SimpleNameExpressionNode>()
            .Where(name => string.Equals(name.IdentifierName, variable, StringComparison.OrdinalIgnoreCase) && !IsMemberName(name));

    // a use of the variable that gives it nothing, or gives it an object of the form.
    private bool KeepsTheFormsObjects(SimpleNameExpressionNode name, Func<ExpressionNode, bool>? isOne) => _parents[name] switch
    {
        MemberAccessExpressionNode or DictionaryAccessExpressionNode or WithStatementNode or TypeOfIsExpressionNode => true,
        VBBinaryOperatorExpressionNode { Token: Tokens.CompareIsOp } => true,
        AssignmentStatementNode { Kind: AssignmentKind.Set } set => !ReferenceEquals(set.Target, name)
            || set.Value is LiteralExpressionNode { StaticValue: VBNothingValue } || (isOne?.Invoke(set.Value) ?? PlacedOf(set.Value) != Placed.Unknown),
        ForEachStatementNode each => ReferenceEquals(each.NextExpression, name) || (isOne is null && ReferenceEquals(each.ControlExpression, name)
            && IsControls(each.CollectionExpression) && IsOfControlsOfTheForm(each.CollectionExpression)),
        CallStatementNode call => IsGivenByValue(call.Callee, call.Arguments, name),
        IndexExpressionNode call => IsGivenByValue(call.Callee, call.Arguments, name),
        _ => false,
    };

    // an argument of a procedure of the module, or of a library's, that cannot give the variable another object.
    private bool IsGivenByValue(ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, SimpleNameExpressionNode name)
        => ParameterOf(callee, arguments, name)?.ParameterKind == ParameterKind.ExplicitByVal;

    // the parameter an argument is given to by its place, a ParamArray for each from its own on; none where the callee is not known.
    private VBParameterSymbol? ParameterOf(ExpressionNode callee, ImmutableArray<ExpressionNode> arguments, SyntaxNode given)
    {
        var at = arguments.ToList().FindIndex(argument => ReferenceEquals(argument, given));
        var parameters = ParametersOf(SymbolOf(callee)).ToList();
        return at < 0 ? null : parameters.ElementAtOrDefault(at) ?? parameters.LastOrDefault() as ParamArrayParameterSymbol;
    }

    // a class's member starts with its implicit Me, which no call writes.
    private static IEnumerable<VBParameterSymbol> ParametersOf(Symbol? called)
        => (called switch
        {
            VBProcedureMemberSymbol procedure => procedure.Parameters,
            VBReturningMemberSymbol returning => returning.Parameters,
            VBEventMemberSymbol raised => raised.Parameters,
            _ => [],
        }).Where(parameter => !parameter.IsImplicitMe);

    private bool IsCalledWithTheFormsObjects(MemberDeclarationNode procedure, string parameter, Func<ExpressionNode, bool>? isOne)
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
            && (isOne?.Invoke(given) ?? PlacedOf(given) != Placed.Unknown));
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

    // the Controls that a control is added to whose ProgID the literal is, and the arguments of the call; none where it is given to anything else.
    private ExpressionNode? CollectionAddedTo(LiteralExpressionNode progId, out ImmutableArray<ExpressionNode> arguments)
    {
        var argument = _parents[progId] is NamedArgumentNode named ? named : (ExpressionNode)progId;
        (var callee, arguments) = _parents[argument] switch
        {
            CallStatementNode call => (call.Callee, call.Arguments),
            IndexExpressionNode call => (call.Callee, call.Arguments),
            _ => default,
        };
        return callee is MemberAccessExpressionNode added && ReferenceEquals(arguments[0], argument)
            && string.Equals(added.Member.IdentifierName, AddMethod, StringComparison.OrdinalIgnoreCase)
            && ReceiverOf(added) is { } collection && IsControls(collection) ? collection : null;
    }

    // a class of RDForms with a scale of its own, a PictureBox: it is in pixels where the code makes one, and in twips in VB6.
    private static bool HasAScale(string progId) => ComponentClasses.ByTypeName(progId)?.Property(ScaleModeMember) is not null;

    // the scale VB6 gives a PictureBox that the code makes, written after the statement that makes it, on its line, where a one-line If keeps it. It is set on
    // the variable the PictureBox is given to, or on the Controls' element of its name; none where neither is there to write.
    private FormCodeEdit? TwipsOfAnAddedControl(LiteralExpressionNode progId, ImmutableArray<ExpressionNode> arguments)
    {
        SyntaxNode call = _parents[progId] is NamedArgumentNode named ? _parents[named] : _parents[progId];
        var statement = call is IndexExpressionNode ? _parents[call] : call;
        var made = statement switch
        {
            AssignmentStatementNode { Kind: AssignmentKind.Set, Target: var target } set when ReferenceEquals(set.Value, call) && IsTheSameAgain(target)
                => TextOfLine(target),
            CallStatementNode { Callee: var callee } when (callee is IndexExpressionNode index ? index.Callee : callee) is MemberAccessExpressionNode added
                && IndexExpressionNode.ArgumentFor(arguments, 1, "Name") is { } given && IsTheSameAgain(given)
                => added.Owner is { } controls && IsTheSameAgain(controls) && TextOfLine(controls) is { } collection
                    && TextOfLine(given) is { } name ? $"{collection}({name})" : null,
            _ => null,
        };
        return made is null ? null : new(statement.SourceLocation.Uri, statement.SourceLocation.Range, "", $": {made}.{ScaleModeMember} = {VB6ScaleMode}");
    }

    // an expression that the port may write a second time: it gives the same object or value, and runs no code. A function and a property, which the code names
    // without parentheses too, may give another one each time.
    private bool IsTheSameAgain(ExpressionNode expression) => expression switch
    {
        InstanceExpressionNode or LiteralExpressionNode => true,
        SimpleNameExpressionNode name => SymbolOf(name) is var symbol && (symbol is null or VBClassModuleSymbol or VBPredeclaredInstanceSymbol
            or VBLocalConstantSymbol or VBConstantMemberSymbol || IsAVariable(symbol) || IsTheResultOfItsProcedure(name) || IsTheFormsControls(name, symbol)),
        MemberAccessExpressionNode access => (access.Owner is null || IsTheSameAgain(access.Owner))
            && SymbolOf(access) is var symbol && (IsAVariable(symbol) || IsTheFormsControls(access, symbol)),
        _ => false,
    };

    private static bool IsAVariable(Symbol? symbol)
        => symbol is VBLocalVariableSymbol or VBParameterSymbol or VBModuleFieldVariableMemberSymbol or VBInstanceFieldVariableMemberSymbol;

    private bool IsTheFormsControls(ExpressionNode expression, Symbol? symbol)
        => IsControls(expression) && (symbol is null || IsAFormsMember(symbol) || IsOfLibrary(symbol));

    // what is written on one line of the form's file.
    private string? TextOfLine(SyntaxNode node)
    {
        var range = node.SourceLocation.Range;
        return range.Start.Line == range.End.Line && range.Start.Line < _lines.Length && range.End.Character <= _lines[range.Start.Line].Length
            ? _lines[range.Start.Line][range.Start.Character..range.End.Character]
            : null;
    }

    // Scale with no points, which gives the scale of a new form or PictureBox: twips in VB6, and pixels in RDForms. ScaleMode = 1 is what VB6 does.
    private FormCodeUse? ScaleUse(GraphicsMethodStatementNode drawn)
    {
        var target = drawn.Target ?? (drawn.IsWithRelative ? WithObjectOf(drawn) : null);
        if (_map.Library != FormsPortMap.VB6.Library || drawn is not { From: null, To: null }
            || !string.Equals(drawn.Token, ScaleMethod, StringComparison.OrdinalIgnoreCase) || !MayBeOfTheForm(target)
            || (target is not null && SymbolOf(CalleeOf(target)) is ITypedSymbol { ResolvedType: VBClassType { Symbol: var type } }
                && IsOfLibrary(type) && PortedClassOf(type) is null))
        {
            return null;
        }

        var end = drawn.SourceLocation.Range.End;
        return PlacedOf(target) == Placed.Unknown
            ? Use(drawn, ScaleMethod, [], OfAnObject(
                new(FormCodeEffect.AnotherResult, "ScaleReset", $"{ScaleModeMember} = {VB6ScaleMode}") { IsOfAnUnknownObject = true }, target, isKnown: false))
            : Use(drawn, ScaleMethod,
                [new(drawn.SourceLocation.Uri, new SourceRange(end, end), "", $"{ScaleModeMember[ScaleMethod.Length..]} = {VB6ScaleMode}")]);
    }

    // what a call of a UserForm's Controls.Add still needs once its ProgID is RDForms': a name, which MSForms makes up, and Visible, which is MSForms' third
    // argument, True where it is left out. RDForms' third is the container, and the control starts hidden.
    private static FormCodeWarning AddWarning(ImmutableArray<ExpressionNode> arguments)
    {
        var isNamed = IndexExpressionNode.ArgumentFor(arguments, 1, "Name") is not null;
        var isGivenVisible = IndexExpressionNode.ArgumentFor(arguments, 2, "Visible") is not null;
        return new(isNamed && !isGivenVisible ? FormCodeEffect.AnotherResult : FormCodeEffect.Fails, isGivenVisible ? "AddedVisible" : "AddedHidden")
        {
            Also = isNamed ? null : "AddedName",
        };
    }

    // the type's name in RDForms, where the names of the library are RDForms'.
    private IReadOnlyList<FormCodeEdit>? TypeEdits(SyntaxNode written, string name, string? library)
        => IsOfRDForms && TypeOf(name, library) is { Kind: TypePortKind.Class or TypePortKind.Enum } type && TypeRange(written) is { } range
            ? [new(written.SourceLocation.Uri, range, "", "", type.RDFormsName)]
            : null;

    // where a class's name is written, with its library where that is written before it; none where the parser does not say.
    private static SourceRange? TypeRange(SyntaxNode written) => written switch
    {
        AsTypeExpressionNode { NameRange: { } name } type => type.QualifierRanges is [var library, ..] ? new SourceRange(library.Start, name.End) : name,
        AsTypeExpressionNode => null,
        _ => written.SourceLocation.Range,
    };
}

// how a length in twips or in points is written for RDForms, whose lengths are Doubles, in pixels: the one place that says so.
internal static class FormLengths
{
    private static decimal PerPixel(LegacyUnit unit) => (decimal)(unit == LegacyUnit.Twips ? Units.TwipsPerDip : Units.PointsPerDip);

    private static string Written(decimal number) => number.ToString("0.##", CultureInfo.InvariantCulture);

    private static string NameOf(LegacyUnit unit) => unit == LegacyUnit.Twips ? "twips" : "points";

    // the form's unit, and the code that converts a length the code reads as read, or, where it is null, a value the code gives one.
    public static (string Unit, string Converted) Converted(LegacyUnit unit, string? read)
        => (NameOf(unit),
            read is null ? $"{FormPorter.Format("AValue")} / {Written(PerPixel(unit))}" : $"{read} * {Written(PerPixel(unit))}");

    // a Single, as the library's is, of the product: a length reads as it was given.
    public static FormCodeEdit Read(LegacyUnit unit, SourceLocation length) => new(length.Uri, length.Range, "CSng(", $" * {Written(PerPixel(unit))})");

    // what the code multiplies a position of the mouse by, which RDForms gives in pixels. The position is a Single, and so is its product with an Integer or
    // with a Single: 0.75 alone would make it a Double.
    private static string PerPixelOfAPosition(LegacyUnit unit) => Written(PerPixel(unit)) + (decimal.IsInteger(PerPixel(unit)) ? "" : "!");

    // what a warning about X and Y names: the unit the handler expects, what the code multiplies them by, and how many of the unit a pixel has.
    public static string[] OfPositions(LegacyUnit unit) => [NameOf(unit), PerPixelOfAPosition(unit), Written(PerPixel(unit))];

    public static FormCodeEdit Position(LegacyUnit unit, SourceLocation position, bool isOperand)
    {
        var converted = $" * {PerPixelOfAPosition(unit)}";
        return isOperand ? new(position.Uri, position.Range, "(", $"{converted})") : new(position.Uri, position.Range, "", converted);
    }

    public static IReadOnlyList<FormCodeEdit> Given(LegacyUnit unit, ExpressionNode value)
    {
        var perPixel = PerPixel(unit);
        FormCodeEdit Edit(ExpressionNode at, string before, string after, string? instead = null)
            => new(at.SourceLocation.Uri, at.SourceLocation.Range, before, after, instead);

        switch (value)
        {
            // a multiple of 3 has a number of pixels that a short literal writes exactly, in either unit.
            case LiteralExpressionNode when WholeOf(value) is { } length && length % 3 == 0:
                return [Edit(value, "", "", Written(length / perPixel))];

            // never a division of a division: the divisor takes the factor.
            case VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor } when WholeOf(divisor) is { } whole:
                return [Edit(divisor, "", "", Written(whole * perPixel))];

            // a Double factor, so that the product of two Integers does not overflow.
            case VBBinaryOperatorExpressionNode { Token: Tokens.DivisionOp, Right: var divisor }:
                var factor = decimal.IsInteger(perPixel) ? $"{Written(perPixel)}#" : Written(perPixel);
                return [IsOperation(divisor) ? Edit(divisor, "((", $") * {factor})") : Edit(divisor, "(", $" * {factor})")];

            default:
                return [IsOperation(value) && value is not VBBinaryOperatorExpressionNode { Token: Tokens.MultiplicationOp }
                    ? Edit(value, "(", $") / {Written(perPixel)}")
                    : Edit(value, "", $" / {Written(perPixel)}")];
        }
    }

    // a whole number of twips, in pixels, where a short literal writes that exactly; none for any other.
    public static string? InPixels(ExpressionNode value)
        => WholeOf(value) is { } twips && twips % 3 == 0 ? Written(twips / PerPixel(LegacyUnit.Twips)) : null;

    private static bool IsOperation(ExpressionNode value) => value is VBOperatorExpression or TypeOfIsExpressionNode or NewExpressionNode;

    public static decimal? WholeOf(ExpressionNode value) => (value as LiteralExpressionNode)?.StaticValue switch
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
