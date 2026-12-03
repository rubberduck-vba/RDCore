using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.LanguageCore.Static.Expressions;

// MS-VBAL §5.6.8
public sealed record class NewExpressionStaticSemantics : IStaticSemantics
{
    private static readonly Lazy<NewExpressionStaticSemantics> _instance = new(() => new(), LazyThreadSafetyMode.PublicationOnly);
    public static NewExpressionStaticSemantics Instance => _instance.Value;

    public StaticSemanticsEvaluationResult DetermineDeclaredType(StaticEvaluationContext context, ExpressionNode expression, params VBType[] operandDeclaredTypes)
    {
        if (expression is not NewExpressionNode newExpression)
        {
            throw new ArgumentException($"Expected a {nameof(NewExpressionNode)}.", nameof(expression));
        }

        // New Project.ClassName (MS-VBAL 5.6.4's type binding context) arrives as a MemberAccessExpressionNode
        // — Owner is the project qualifier, Member the class name. A deeper/other shape (a qualifier
        // that isn't itself a bare name, say) isn't modeled — defer rather than misreport.
        var (qualifier, typeName) = newExpression.TypeExpression switch
        {
            SimpleNameExpressionNode simple => (null, simple.IdentifierName),
            MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner, Member: { } member } => (owner.IdentifierName, member.IdentifierName),
            _ => (null, (string?)null),
        };

        if (typeName is null)
        {
            return StaticSemanticsEvaluationResult.Success(VBUnknownType.TypeInfo);
        }

        var result = VBProjectSymbol.ResolveQualifiedType(
            context.Resolver, qualifier, typeName, context.Scope.Uri, ProjectVisibility.Instance, ProjectVisibility.ProjectOf(context.Scope));
        if (result.IsError)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(result.ErrorId!.Value, expression.SourceLocation,
                $"'{typeName}' — {result.Candidates.Length} candidates: {string.Join(", ", result.Candidates.Select(candidate => SymbolUri.QualifiedNameOf(candidate.ParentUri)))}"));
        }

        // a document module's objects are its host's to make, in its own project too (MS-VBA: Invalid use of New keyword).
        if (result.Symbol is VBClassModuleSymbol { IsDocument: true } document)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_DocumentModule_Verbose, document.Name)));
        }

        // MS-VBAL §5.2.3.1.4: a class of a library its type library does not say can be created - an interface (New Range), a class with no
        // TYPEFLAG_FCANCREATE (New Office.CommandBars) - is not a class New can create (MS-VBA, observed in Excel). A class of a referenced source project
        // has an instancing mode (MS-VBAL §5.2.4.1.1), as the project's own has, which is decided below.
        if (result.Symbol is VBClassModuleSymbol libraryClass && SymbolProperties.IsOfALibraryProject(libraryClass)
            && libraryClass.GetProperty(SymbolProperties.Library) is { } library
            && !libraryClass.GetProperty(SymbolProperties.Creatable))
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNewKeyword, expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_InvalidUseOfNewKeyword_NewNotCreatable_Verbose, libraryClass.Name, library)));
        }

        if (result.Symbol is VBClassModuleSymbol classModule)
        {
            // MS-VBAL §5.2.4.1.1 (instancing): a class that is Public Not Creatable cannot be instantiated from another project, and a Private one - the
            // default, with VB_Creatable = False too - from none but its own.
            return classModule.GetProperty(SymbolProperties.Creatable) || IsInTheProjectOf(context, classModule)
                ? StaticSemanticsEvaluationResult.Success(VBClassType.Of(classModule))
                : StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, expression.SourceLocation,
                    $"'{typeName}' is not creatable (Attribute VB_Creatable = False)."));
        }

        // resolved to something that isn't a class (TypeMismatch), or didn't resolve at all
        // (UserDefinedTypeNotDefined) - either way, MS-VBAL 5.6.8 requires an instantiable class.
        if (!result.IsResolved)
        {
            // a name that resolves to nothing is the error of a declared type of that name (UserDefinedTypeNotDefined), and its message names it: a qualifier that
            // is nothing this project can see is most likely a library that is not referenced (New stdole.StdFont, without the OLE Automation reference).
            var name = qualifier is null ? typeName : $"{qualifier}.{typeName}";
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeNotDefined, expression.SourceLocation,
                qualifier is not null && context.Resolver.ResolveQualifier(qualifier, ScopeKind.Global, context.Scope.Uri).Symbol is null
                    ? string.Format(Exceptions.VBCompileError_NewTypeQualifierNotResolved_Verbose, name, qualifier)
                    : string.Format(Exceptions.VBCompileError_NewTypeNotResolved_Verbose, name)));
        }

        return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, expression.SourceLocation,
            $"'{typeName}' does not reference an instantiable class."));
    }

    // the project is the class module's parent, and the one the expression is written in is the project scope above it. (Compared by the whole address:
    // a Uri's equality ignores its fragment.)
    private static bool IsInTheProjectOf(StaticEvaluationContext context, VBClassModuleSymbol classModule)
        => context.Scope.SelfAndAncestors().FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Project) is { } project
            && string.Equals(project.Uri.AbsoluteUri, classModule.ParentUri.AbsoluteUri, StringComparison.Ordinal);
}
