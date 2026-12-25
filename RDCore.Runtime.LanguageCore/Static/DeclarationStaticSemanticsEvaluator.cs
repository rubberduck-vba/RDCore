using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using System.Globalization;
using RDCore.SDK.Semantics;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2, §5.6.16.7
public static class DeclarationStaticSemanticsEvaluator
{
    // MS-VBAL sets no limit; MS-VBA compiles 10,800 module-level names and not 11,000 (Out of memory).
    // a round number below that, so a module RD-VBA compiles is one MS-VBA compiles.
    public const int MaxModuleNames = 10_000;

    public static ImmutableArray<VBCompileErrorInfo> Evaluate(
        Symbol module, IReadOnlyList<VBTypeMemberSymbol> members, ISymbolResolver resolver, DeclarationRules rules = DeclarationRules.Default)
    {
        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();

        if (rules.HasFlag(DeclarationRules.DeclaredTypes))
        {
            CheckDeclaredTypes(module, members, resolver, errors);

            // which types a public member may be declared with depends on the types its declarations name, resolved.
            errors.AddRange(PublicMemberSemantics.Evaluate(module, members, resolver));

            // what a constant's value names - a constant, a variable, a function - is known once every name resolves.
            errors.AddRange(ConstantExpressionStaticSemantics.Evaluate(members, resolver, module is VBModuleSymbol { Directives.Base: var optionBase } ? optionBase : 0));
        }

        if (module is VBClassModuleSymbol classModule)
        {
            errors.AddRange(ClassModuleEventSemantics.Evaluate(classModule, resolver));
            errors.AddRange(ImplementsSemantics.Evaluate(classModule, resolver));
        }

        return errors.ToImmutable();
    }

    // MS-VBA compiles a WithEvents variable of a control's name and class, which only seems to shadow the control: RD-VBA refuses it with the same error.
    // RD-VBAL §5.2.4: a form's code can't declare a control's name, nor, for some kinds of declaration, the name of one of the form's own members. A branch that
    // is not compiled is not part of the module (MS-VBAL §3.4).
    public static ImmutableArray<VBCompileErrorInfo> CheckDesigner(
        ModuleNode module, FormDescriptor? designer, ISymbolResolver resolver, Symbol symbol, StaticSemanticsOptions options = default)
    {
        if (designer is null)
        {
            return [];
        }

        var controls = designer.DeclaredControls().Select(control => control.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var members = OwnMemberNames(designer, resolver, symbol);
        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        foreach (var child in module.Children.Where(child => !options.IsDeadAt(child.SourceLocation)))
        {
            var name = child switch
            {
                VariableDeclarationNode variable => variable.Name,
                ConstantDeclarationNode constant => constant.Name,
                ExternalMemberDeclarationNode external => external.Name,
                // the name of a type is bound in another context than a value's (MS-VBAL §5.6.4), as CheckSyntax has it
                MemberDeclarationNode { MemberKind: not (MemberKind.UserDefinedTypeField or MemberKind.Enum or MemberKind.UserDefinedType) } member => member.Name,
                _ => string.Empty,
            };

            if (controls.Contains(name))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.MemberAlreadyExistsInDesigner, child.SourceLocation,
                    string.Format(Exceptions.VBCompileError_MemberAlreadyExistsInDesigner_Verbose, name)));
            }
            else if (members.Contains(name) && IsRefusedAsAFormsMember(child, designer.Kind))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.MemberAlreadyExistsInDesigner, child.SourceLocation,
                    string.Format(Exceptions.VBCompileError_MemberAlreadyExistsInForm_Verbose, name)));
            }
        }

        return errors.ToImmutable();
    }

    // VB6 refuses a constant and a Private variable of a member's name. Excel compiles a UserForm's `Private Const Tag`; a UserForm's Private variable is not
    // refused either.
    private static bool IsRefusedAsAFormsMember(SyntaxNode declaration, FormDesignerKind kind) => declaration switch
    {
        VariableDeclarationNode variable => kind == FormDesignerKind.VisualBasic6 || variable.AccessModifier == AccessModifier.Public,
        ConstantDeclarationNode => kind == FormDesignerKind.VisualBasic6,
        MemberDeclarationNode { MemberKind: MemberKind.Procedure } => true,
        _ => false,
    };

    // the names of the form's own members a declaration is refused for. A UserControl's members are its base class's, and not its own; what RD-VBA adds or
    // a library hides is not refused.
    private static HashSet<string> OwnMemberNames(FormDescriptor designer, ISymbolResolver resolver, Symbol module)
    {
        if (designer is not { BaseClass: null, Kind: FormDesignerKind.VisualBasic6 or FormDesignerKind.MSForms })
        {
            return [];
        }

        var names = FormClasses.MembersOf(designer, resolver, module.Uri, module.WorkspaceRoot)
            .Where(member => !member.GetProperty(SymbolProperties.LibraryAddition)
                && (member.GetProperty(SymbolProperties.MemberFlags) & SymbolProperties.HiddenMemberFlag) == 0)
            .Select(member => member.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // whether VB6 and Excel refuse these two is not known: RD-VBA leaves them free.
        names.ExceptWith(["Name", "Count"]);
        return names;
    }

    // MS-VBAL §5.2
    // reads the syntax tree, not the symbols: a name declared twice as the same kind is one symbol by then. MS-VBAL §3.4: the branches of a conditional
    // compilation block that are not live are not part of the module, so what one declares is not a declaration of it; options.DeadRanges or options.DeadAt
    // names them, and a caller that has not evaluated the blocks passes neither, which reads every branch as an alternative of the others.
    public static ImmutableArray<VBCompileErrorInfo> CheckSyntax(
        ModuleNode module, ConditionalCompilationBlocks blocks, StaticSemanticsOptions options = default)
    {
        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        var seen = new Dictionary<string, List<(MemberKind? Kind, SourceLocation Location)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in module.Children.Where(child => !options.IsDeadAt(child.SourceLocation)))
        {
            var (name, kind) = child switch
            {
                VariableDeclarationNode variable => (variable.Name, default(MemberKind?)),
                ConstantDeclarationNode constant => (constant.Name, default(MemberKind?)),
                ExternalMemberDeclarationNode external => (external.Name, default(MemberKind?)),
                MemberDeclarationNode { MemberKind: MemberKind.Event or MemberKind.UserDefinedTypeField } => (string.Empty, default(MemberKind?)),
                MemberDeclarationNode member => (member.Name, member.MemberKind),
                _ => (string.Empty, default(MemberKind?)),
            };

            if (name.Length == 0)
            {
                continue;
            }

            // the name of a type and the name of a value are bound in different contexts (MS-VBAL §5.6.4): an Enum and a property of the one name are
            // both declared once, and `Property Get PlayerType() As PlayerType` is how code says that.
            var key = (kind is MemberKind.Enum or MemberKind.UserDefinedType ? "type:" : "value:") + name;
            if (!seen.TryGetValue(key, out var declarations))
            {
                seen.Add(key, declarations = []);

                // RD-VBA compiles a module of at most MaxModuleNames names, and the one past them is "Out of memory", as MS-VBA has it of the names past its
                // own count (recorded in Excel: between 10,800 and 11,000).
                if (seen.Count == MaxModuleNames + 1)
                {
                    errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.OutOfMemory, child.SourceLocation,
                        string.Format(CultureInfo.CurrentCulture, Exceptions.VBCompileError_OutOfMemory_ModuleNames_Verbose, MaxModuleNames)));
                }
            }

            // MS-VBA names a name a module declares twice, whatever the two are - two variables, two procedures, a constant and a variable - by the
            // ambiguity it makes: "Ambiguous name detected" (Excel-verified); a procedure's own duplicates are "Duplicate declaration in current scope".
            if (declarations.Any(prior => !AreOneDeclaration(prior, (kind, child.SourceLocation), blocks)))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.AmbiguousName, child.SourceLocation, $"'{name}' is declared more than once in this module."));
            }

            declarations.Add((kind, child.SourceLocation));
        }

        // MS-VBAL §5.2.1: a module states each option directive at most once, whatever its value, so `Option Base 1` after `Option Base 0` is the option
        // stated twice. MS-VBA refuses the second statement: "Duplicate Option statement" (observed in Excel). The branches of a conditional compilation
        // block that each state it are one statement of it, as they are one declaration of a name. MS-VBAL §3.4: a branch that is not live is not part of the
        // module, and neither is an option it states (options.DeadRanges, as for the declarations above).
        var optionStatements = new Dictionary<ModuleOptions, List<SourceLocation>>();
        foreach (var directive in module.Children.OfType<ModuleOptionDirectiveNode>().Where(directive => !options.IsDeadAt(directive.SourceLocation)))
        {
            var option = DirectiveOf(directive.ModuleOption);
            if (!optionStatements.TryGetValue(option, out var statements))
            {
                optionStatements.Add(option, statements = []);
            }

            if (statements.Any(prior => !blocks.AreAlternatives(prior, directive.SourceLocation)))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.DuplicateOptionStatement, directive.SourceLocation,
                    string.Format(Exceptions.VBCompileError_DuplicateOptionStatement_Verbose, NameOf(option))));
            }

            statements.Add(directive.SourceLocation);
        }

        // MS-VBAL §5.3.1.4: `As Long()` - a type written with () - is what a Function, a Property Get or a Declare's Function returns, and nothing else is
        // declared with one: a variable, a constant, a field of a Type, a parameter or the elements of a ReDim are an array by the () after the name (MS-VBA:
        // a syntax error, observed in Excel).
        foreach (var declaration in module.Descendants().Where(node => node is not (MemberDeclarationNode { MemberKind: MemberKind.Function or MemberKind.PropertyGet
            or MemberKind.ExternalFunction } or ExternalMemberDeclarationNode)))
        {
            foreach (var asType in declaration.Children.OfType<AsTypeExpressionNode>().Where(asType => asType.IsArrayDef))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, asType.SourceLocation,
                    string.Format(Exceptions.VBCompileError_ArrayTypeOnlyReturned_Verbose, asType.TypeName)));
            }
        }

        // an array parameter is passed by reference, and one declared ByVal is refused - of a procedure, a property, an event or a Declare alike (MS-VBA: "Array
        // argument must be ByRef", observed in Excel; RD-VBAL §5.3.1.5). A ParamArray is written with neither ByVal nor ByRef (MS-VBA: "Expected:
        // identifier", a syntax error).
        foreach (var parameter in module.Descendants().OfType<ParameterDeclarationNode>())
        {
            if (parameter is { IsParamArray: true, ParameterKind: ParameterKind.ExplicitByVal or ParameterKind.ExplicitByRef })
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, parameter.SourceLocation,
                    string.Format(Exceptions.VBCompileError_ParamArrayPassingMode_Verbose, parameter.Name)));
            }
            else if (parameter is { IsArray: true, ParameterKind: ParameterKind.ExplicitByVal })
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.ArrayArgumentMustBeByRef, parameter.SourceLocation,
                    string.Format(Exceptions.VBCompileError_ArrayArgumentMustBeByRef_Declaration_Verbose, parameter.Name)));
            }
        }

        // MS-VBAL §5.3.1.5: a ParamArray is written `x() [As Variant]`. A procedure's written with neither () nor a type is refused, over its name (MS-VBA:
        // "ParamArray must be declared as an array of Variant", observed in Excel). A branch that is not compiled is not part of the module (§3.4).
        foreach (var parameter in module.Descendants().OfType<MemberDeclarationNode>()
            .Where(member => member.MemberKind is MemberKind.Procedure or MemberKind.Function or MemberKind.PropertyGet or MemberKind.PropertyLet
                or MemberKind.PropertySet)
            .SelectMany(member => member.Children.OfType<ParameterDeclarationNode>())
            .Where(parameter => parameter is { IsParamArray: true, IsArray: false, TypeHint: null, ParameterKind: ParameterKind.ImplicitByRef }
                && !parameter.Children.OfType<AsTypeExpressionNode>().Any()
                && !options.IsDeadAt(parameter.SourceLocation)))
        {
            var location = new SourceLocation(parameter.SourceLocation.Uri, parameter.NameRange ?? parameter.SourceLocation.Range);
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.ParamArrayMustBeAnArrayOfVariant, location,
                string.Format(Exceptions.VBCompileError_ParamArrayMustBeAnArrayOfVariant_Verbose, parameter.Name)));
        }

        // MS-VBAL §5.6.13.1: the last positional argument of a list is required (required-positional-argument), so a list does not end with an omitted one: `F(1, )`
        // and `S 1,` are syntax errors, for an Optional parameter too, as MS-VBA has them (observed in Excel). `F()` is a list of
        // no argument, which the parser reads as one omitted argument alone.
        foreach (var arguments in module.Descendants().Select(node => node switch
        {
            IndexExpressionNode call => call.Arguments,
            CallStatementNode call => call.Arguments,
            _ => default,
        }).Where(arguments => !arguments.IsDefault && arguments is [_, _, ..] && arguments[^1] is MissingArgumentNode))
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, arguments[^1].SourceLocation,
                Exceptions.VBCompileError_TrailingOmittedArgument_Verbose));
        }

        return errors.ToImmutable();
    }

    // MS-VBAL §5.2.3.1.2, §5.2.4.2, §5.2.4.3: WithEvents, Implements and Event are written in a class module. In any other module each is refused (MS-VBA:
    // "Only valid in object module", observed in Excel). A branch that is not compiled is not part of the module (§3.4).
    public static ImmutableArray<VBCompileErrorInfo> CheckObjectModuleOnly(ModuleNode syntax, Symbol module, StaticSemanticsOptions options = default)
    {
        if (module is VBClassModuleSymbol)
        {
            return [];
        }

        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        foreach (var child in syntax.Children.Where(child => !options.IsDeadAt(child.SourceLocation)))
        {
            var verbose = child switch
            {
                VariableDeclarationNode { IsWithEvents: true } variable =>
                    string.Format(Exceptions.VBCompileError_OnlyValidInObjectModule_WithEvents_Verbose, variable.Name),
                ImplementsDirectiveNode => Exceptions.VBCompileError_OnlyValidInObjectModule_Implements_Verbose,
                MemberDeclarationNode { MemberKind: MemberKind.Event } member =>
                    string.Format(Exceptions.VBCompileError_OnlyValidInObjectModule_Event_Verbose, member.Name),
                _ => null,
            };

            if (verbose is not null)
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.OnlyValidInObjectModule, child.SourceLocation, verbose));
            }
        }

        return errors.ToImmutable();
    }

    private static bool AreOneDeclaration((MemberKind? Kind, SourceLocation Location) prior, (MemberKind? Kind, SourceLocation Location) next, ConditionalCompilationBlocks blocks)
        => blocks.AreAlternatives(prior.Location, next.Location)
            || (prior.Kind is { } priorKind && priorKind.IsProperty() && next.Kind is { } nextKind && nextKind.IsProperty() && priorKind != nextKind);

    // the directive an option is a value of: each value of Option Compare and of Option Base is that one directive (MS-VBAL §5.2.1.1, §5.2.1.2).
    private static ModuleOptions DirectiveOf(ModuleOptions option) => option switch
    {
        ModuleOptions.OptionCompareText or ModuleOptions.OptionCompareDatabase => ModuleOptions.OptionCompareBinary,
        ModuleOptions.OptionBase1 => ModuleOptions.OptionBase0,
        _ => option,
    };

    private static string NameOf(ModuleOptions directive) => directive switch
    {
        ModuleOptions.OptionCompareBinary => "Option Compare",
        ModuleOptions.OptionBase0 => "Option Base",
        ModuleOptions.OptionExplicit => "Option Explicit",
        ModuleOptions.OptionPrivateModule => "Option Private Module",
        ModuleOptions.OptionStrict => "Option Strict",
        _ => directive.ToString(),
    };

    // MS-VBAL §5.6.4: a declared type is bound in the type binding context. A name that did not resolve where the declaration was read, which may have been
    // before what it names was defined, is resolved again as seen from the module: an error is a name that still does not, or one that is a procedural
    // module, which the declaration could not have read as a type either.
    private static void CheckDeclaredTypes(
        Symbol module, IReadOnlyList<VBTypeMemberSymbol> members, ISymbolResolver resolver, ImmutableArray<VBCompileErrorInfo>.Builder errors)
    {
        foreach (var member in members)
        {
            CheckDeclaredType(module, member, member.SelectionRange, member.ParentUri, resolver, errors);
            CheckAutoInstantiation(module, member, member.SelectionRange, member.ParentUri, errors);

            // a field of a user-defined type is the type's, not the module's, and comes with it. Only a procedural module is refused as its type: a name that
            // does not resolve is not checked there, and loads as it did before a field's type was checked at all.
            foreach (var field in member is VBUserDefinedTypeMemberSymbol { Members.IsDefault: false } userDefinedType ? userDefinedType.Members : [])
            {
                CheckDeclaredType(module, field, field.SelectionRange, member.ParentUri, resolver, errors, onlyAModule: true);
            }

            foreach (var parameter in MemberParameters.Of(member))
            {
                CheckDeclaredType(module, parameter, parameter.SelectionRange, member.ParentUri, resolver, errors,
                    mayBeAny: member is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol);
                // an event's is the one MS-VBA compiles.
                if (member is not VBEventMemberSymbol)
                {
                    CheckByValRecord(module, parameter, member.ParentUri, resolver, errors);
                }
            }

            // a local constant's type is refused only for a procedural module, as a field's is: a name that does not resolve loads, as it did when the
            // language server sent that name as no type at all.
            foreach (var local in MemberLocals.Of(member))
            {
                CheckDeclaredType(module, local, local.SelectionRange, member.ParentUri, resolver, errors, onlyAModule: local is VBLocalConstantSymbol);
                CheckAutoInstantiation(module, local, local.SelectionRange, member.ParentUri, errors);
            }
        }
    }

    // MS-VBAL §5.2.3.1.4: "The specified type of an <as-auto-object> element MUST be a named class", of which an object is created - of an array's, each
    // element's. MS-VBA reads the name of a type that is no class at all - a number, a String, a Boolean, a Date, Variant, Object - as a syntax error, and
    // calls one that is no class - a user-defined type, an enumeration - an invalid use of New (observed in Excel).
    private static void CheckAutoInstantiation(
        Symbol module, Symbol declared, SourceRange range, Uri document, ImmutableArray<VBCompileErrorInfo>.Builder errors)
    {
        if (!declared.GetProperty(SymbolProperties.AutoInstantiated) || declared is not ITypedSymbol { ResolvedType: var declaredType })
        {
            return;
        }

        var location = new SourceLocation(document, range);
        var type = declaredType is VBArrayType array ? array.ItemType : declaredType;
        if (type is VBNumericType or VBStringType or VBBooleanType or VBDateType or VBVariantType or VBObjectType)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.SyntaxError, location, $"New {type.Name}"));
            return;
        }

        if (type is VBUserDefinedType or VBEnumType)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, location,
                string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_NotAClass_Verbose, declared.Name, type.Name)));
            return;
        }

        // MS-VBAL §5.2.3.1.2: a WithEvents variable is assigned the object whose events it handles; it is not one that makes an object of its own (MS-VBA, observed
        // in Excel).
        if (declared.GetProperty(SymbolProperties.WithEvents))
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, location,
                string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_WithEvents_Verbose, declared.Name)));
            return;
        }

        // a document module's objects are its host's to make, in its own project too: MS-VBA refuses `Dim s As New Sheet1`.
        if (type is VBClassType { Symbol.IsDocument: true } hosted)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, location,
                string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_DocumentModule_Verbose, hosted.Symbol.Name)));
            return;
        }

        // MS-VBAL §5.2.3.1.4: "The instancing mode of the specified type of an <as-auto-object> MUST NOT be Public Not Creatable unless that type is defined in
        // the same project" - a class of a library its type library does not say can be created: an interface (As New Font), a class with no
        // TYPEFLAG_FCANCREATE (As New Office.CommandBarButton). MS-VBA says so too (observed in Excel). One the library says can be
        // created compiles, whether or not anything creates it when the program runs (As New ErrObject).
        if (type is VBClassType { Symbol: var classModule } && classModule.GetProperty(SymbolProperties.Library) is { } library
            && !classModule.GetProperty(SymbolProperties.Creatable))
        {
            // a class of a referenced source project (MS-VBAL §4.1) has an instancing mode (§5.2.4.1.1): one that is not creatable is created in its
            // own project only.
            if (SymbolProperties.IsOfALibraryProject(classModule))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, location,
                    string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_NotCreatable_Verbose, declared.Name, classModule.Name, library)));
            }
            else if (!SymbolProperties.IsDefinedInProject(classModule, module.WorkspaceRoot))
            {
                errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, location, string.Format(
                    Exceptions.VBCompileError_InvalidUseOfNewKeyword_NotCreatableFromAnotherProject_Verbose, declared.Name, classModule.Name, library)));
            }
        }
    }

    // onlyAModule: the declaration is refused only when its type is a procedural module, and a name that does not resolve is left alone.
    private static void CheckDeclaredType(
        Symbol module, Symbol declared, SourceRange range, Uri document, ISymbolResolver resolver, ImmutableArray<VBCompileErrorInfo>.Builder errors,
        bool mayBeAny = false, bool onlyAModule = false)
    {
        if (declared is not ITypedSymbol { ResolvedType: var type } || Unresolved(type) is not { } name
            // `As Any` is a type only of a parameter of an external procedure, which takes whatever it is given (MS-VBAL §5.2.3.5 leaves its parameters to the
            // implementation).
            || mayBeAny && string.Equals(name, VBTypeNames.VBAny, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var (bound, _) = TypeNameClassifier.Classify(name, module.Uri, resolver, module.WorkspaceRoot);
        if (bound is TypeNameClass.Type || onlyAModule && bound is TypeNameClass.Unresolved)
        {
            return;
        }

        if (NoTypeError(bound, name, new SourceLocation(document, range)) is { } error)
        {
            errors.Add(error);
            return;
        }

        // a qualifier that is nothing this project can see is most likely a library that is not referenced: the error says so, where the name alone would not.
        var qualifier = name.LastIndexOf('.') is >= 0 and var split ? name[..split] : null;
        var verbose = qualifier is not null && resolver.ResolveQualifier(qualifier.Split('.')[0], ScopeKind.Global, module.Uri).Symbol is null
            ? string.Format(Exceptions.VBCompileError_DeclaredTypeQualifierNotResolved_Verbose, name, qualifier)
            : string.Format(Exceptions.VBCompileError_DeclaredTypeNotResolved_Verbose, name);

        errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeNotDefined, new SourceLocation(document, range), verbose));
    }

    // MS-VBAL §5.6.10
    internal static VBCompileErrorInfo? NoTypeError(TypeNameClass bound, string name, SourceLocation location) => bound switch
    {
        TypeNameClass.ProceduralModule => VBCompileErrorInfo.For(VBCompileErrorId.ModuleIsNotAValidType, location,
            string.Format(Exceptions.VBCompileError_DeclaredTypeIsAProceduralModule_Verbose, name)),
        TypeNameClass.LibraryModule => VBCompileErrorInfo.For(VBCompileErrorId.AutomationTypeNotSupported, location,
            string.Format(Exceptions.VBCompileError_DeclaredTypeIsALibraryModule_Verbose, name)),
        TypeNameClass.Project => VBCompileErrorInfo.For(VBCompileErrorId.ExpectedUserDefinedTypeNotProject, location,
            string.Format(Exceptions.VBCompileError_DeclaredTypeIsAProject_Verbose, name)),
        _ => null,
    };

    // a record is passed by reference: MS-VBA refuses a parameter of a user-defined type declared ByVal, "User-defined type may not be passed ByVal" (observed in
    // Excel) - of a property and a Declare too, a Property Let's value parameter among them - where MS-VBAL
    // §5.3.1.5 sets no such rule. An array of records is no record, and an array parameter is refused ByVal anyway.
    private static void CheckByValRecord(
        Symbol module, VBParameterSymbol parameter, Uri document, ISymbolResolver resolver, ImmutableArray<VBCompileErrorInfo>.Builder errors)
    {
        if (parameter.ParameterKind is not ParameterKind.ExplicitByVal)
        {
            return;
        }

        var record = parameter.ResolvedType switch
        {
            VBUserDefinedType declared => declared.Symbol.Name,
            VBUnresolvedType { DeclaredName: var name } when resolver.ResolveType(name, ScopeKind.Global, module.Uri).Symbol is VBUserDefinedTypeMemberSymbol => name,
            _ => null,
        };

        if (record is not null)
        {
            errors.Add(VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeMayNotBePassedByVal, new SourceLocation(document, parameter.SelectionRange),
                string.Format(Exceptions.VBCompileError_UserDefinedTypeMayNotBePassedByVal_Verbose, parameter.Name, record)));
        }
    }

    // the name a declared type was written with, when it did not resolve; for an array, its element's.
    private static string? Unresolved(VBType type) => type switch
    {
        VBUnresolvedType unresolved => unresolved.DeclaredName,
        VBArrayType array => Unresolved(array.ItemType),
        _ => null,
    };
}

[Flags]
public enum DeclarationRules
{
    Default = 0,

    // asked for only once everything is defined: a module defined before the one it names does not resolve it yet.
    DeclaredTypes = 1,
}
