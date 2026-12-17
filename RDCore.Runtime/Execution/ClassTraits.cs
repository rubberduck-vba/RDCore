using RDCore.Runtime.Execution.External;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution;

// what making an object of a class, and letting go of one, asks of the class: found once for the class, and the same for each of its objects. What it is
// found from (the class's members, the interfaces it implements, its properties) is the symbol's own and does not change: an edit makes another symbol.
internal sealed class ClassTraits
{
    private static readonly ConditionalWeakTable<VBClassModuleSymbol, ClassTraits> Known = [];

    private ClassTraits(VBClassModuleSymbol classModule)
    {
        IsForm = FormObject.IsFormClass(classModule);
        IsExternal = ExternalObjectCreation.IsExternal(classModule);
        IsUnregistered = classModule.GetProperty(SymbolProperties.Unregistered);
        IsVbaCode = !SymbolProperties.IsOfALibraryProject(classModule) && classModule.GetProperty(SymbolProperties.ExternalTarget) is null;
        Initialize = HandlerOf(classModule, ClassLifecycleInterface.Initialize);
        Terminate = HandlerOf(classModule, ClassLifecycleInterface.Terminate);
    }

    public static ClassTraits Of(VBClassModuleSymbol classModule) => Known.GetValue(classModule, static classModule => new ClassTraits(classModule));

    // what the class of a live object is now: kept with the class the objects of its layout are of (ObjectInstance.Traits).
    public static ClassTraits Of(IObjectInstance live) => live is ObjectInstance instance ? instance.Traits : Of(live.ClassModule);

    public bool IsForm { get; }

    // a class of a library other than the standard one, whose objects its library makes (ExternalObjectCreation).
    public bool IsExternal { get; }

    // a class no server is registered for (NewExpressionRuntimeSemantics.CreationFailure).
    public bool IsUnregistered { get; }

    // a class of the workspace, or of a source project it references.
    public bool IsVbaCode { get; }

    // the procedure of the class that handles the event; none when it has none, and the event is handled by its own default, which is empty
    // (SymbolProperties.DefaultImplementation): dispatching to it runs nothing.
    public VBTypeMemberSymbol? Initialize { get; }

    public VBTypeMemberSymbol? Terminate { get; }

    private static VBTypeMemberSymbol? HandlerOf(VBClassModuleSymbol classModule, VBTypeMemberSymbol interfaceMember)
    {
        foreach (var implemented in classModule.ImplementedInterfaces)
        {
            // the member is the interface's own: a Uri's fragment is where a symbol's identity lives.
            if (implemented.Uri.AbsoluteUri == interfaceMember.ParentUri.AbsoluteUri)
            {
                return classModule.FindImplementation(implemented, interfaceMember);
            }
        }

        return null;
    }
}
