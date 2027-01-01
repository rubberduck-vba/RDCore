using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;

namespace RDCore.Runtime.Execution;

/// <summary>
/// What a standard module was when it was unloaded, which puts it back (<see cref="ModuleUnloader.TryRestore"/>).
/// </summary>
/// <param name="Module">The address of the module.</param>
/// <param name="Symbols">What was defined under it.</param>
/// <param name="Scopes">The scopes of the session, the module's among them.</param>
/// <param name="Code">What the image had of it.</param>
/// <param name="Model">What was stored of its code; <see langword="null"/> when the code is to be loaded again.</param>
/// <param name="Version">The version of the session's symbols once it was unloaded.</param>
internal sealed record class UnloadedModule(
    Uri Module, IReadOnlyList<Symbol> Symbols, ScopeTree Scopes, ProgramImage.ModuleCode Code, SemanticModelStore.Stored? Model, int Version);
