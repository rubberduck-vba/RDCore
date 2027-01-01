# 2.6.5 Diagnostics Pipeline

The language server does not compute diagnostics itself. Diagnostics are served by an LSP pull pipeline (`textDocument/diagnostic`) that asks *diagnostics providers*. The pipeline gives each result a result identity and gates its results on the document version.

## Providers

A *diagnostics provider* is a platform extension whose manifest advertises the [DiagnoseDocument](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Client.DiagnoseDocument.html) capability. The extension declares it with the assembly attribute `[assembly: ProvidesCorePlatformClientCapability<DiagnoseDocument>]` ([`ProvidesCorePlatformClientCapabilityAttribute<T>`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Client.ProvidesCorePlatformClientCapabilityAttribute-1.html)). `rdc.exe describe-ext` records the declaration in the extension's `extension.manifest.json`; see [**RD-VBAL §1.1.5** Extension Manifest](rd-vbal.1.1.5.extension-manifest.md).

The set of registered capabilities, not a hard-coded list, determines which extensions the language server asks for diagnostics.

|Provider|Registration|
|---|---|
|**RDCore.Diagnostics**|The core-bundled diagnostics provider. It is always brought up during platform assembly.|
|Other extensions|Register as diagnostics providers alongside RDCore.Diagnostics.|

With no diagnostics provider registered, a workspace has no diagnostics.

## Pull Model

Diagnostics use the **LSP 3.17 pull model** (`textDocument/diagnostic`). When the editor asks for the diagnostics of a document, the language server acts as orchestrator:

1. It resolves the workspace document and its current version.
2. It parses the document. This parse is the authoritative parse.
3. It fans the parsed [ModuleParseResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.ModuleParseResult.html) (see [**RD-VBAL §3.0** Abstract Syntax Tree](rd-vbal.3.0.syntax-tree.md)) out to every registered provider, over the internal `rdcore/diagnostics/document` request.
4. It aggregates the LSP `Diagnostic`s the providers return, collapsing exact duplicates (the same range, code, source and message).
5. It answers the pull.

The language server reuses RDCore.Diagnostics' last `rdcore/diagnostics/document` answer for a module while what the request would carry, and the references of the module's project, are unchanged. A change of the live settings, a restart of the extension and closing the document have it asked again. Once the client sets a setting of RDCore.Diagnostics, or the user's settings file does before the client has said its settings, it is asked every time until the language server is restarted. Every other provider, another publisher's extension included, is asked every time, since it may answer from more than the request carries.

The language server owns the document and parser state and pushes them down to the diagnostics providers. A diagnostics provider therefore needs no parser or file-system access of its own.

Each diagnostics provider projects its own findings to LSP `Diagnostic`s through [ICoreDiagnosticsFactory](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Diagnostics.ICoreDiagnosticsFactory.html).

The language server also answers `workspace/diagnostic`, and pushes diagnostics (`textDocument/publishDiagnostics`) to a client that does not pull them.

## rdcore/diagnostics/document

|Hop|Protocol|
|---|---|
|Editor → language server|plain LSP (`textDocument/diagnostic`)|
|Language server → diagnostics provider|RDCore request `rdcore/diagnostics/document` ([DiagnoseDocumentParams](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.DiagnoseDocumentParams.html), answered by a [DiagnoseDocumentResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.DiagnoseDocumentResult.html))|

The editor edge of the diagnostics pipeline stays plain LSP throughout. Only the language-server-to-provider hop is an RDCore request.

The `rdcore/diagnostics/document` request carries the parse result ([DiagnoseDocumentPayload](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.DiagnoseDocumentPayload.html)) as a [PlatformJson](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Platform.Protocol.PlatformJson.html) string, because the syntax tree is polymorphic. It also carries the module's kind (`ModuleKind`), as the project and the module's text say: each module of a file of blocks has its own, and a document module is sent as one. With the parse result goes what the environment host found out about the module (`Semantics`), when it has the module and the project does not refuse it.

## rdcore/diagnostics/projectModules

|Hop|Protocol|
|---|---|
|Language server → diagnostics provider|RDCore request `rdcore/diagnostics/projectModules` ([DiagnoseProjectModulesParams](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.DiagnoseProjectModulesParams.html), answered by a [DiagnoseProjectModulesResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.DiagnoseProjectModulesResult.html))|

A provider that declares the `DiagnoseProjectModules` capability has analyzers that read every module of a project at once ([IProjectModulesAnalyzer](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.IProjectModulesAnalyzer.html)). The request carries the project file, what it declares, and every module of the project, each as `rdcore/diagnostics/document` carries it; the semantics go only as described below. The provider answers with the diagnostics of each module that has some, and the version of the module they were found of.

- The diagnostics of a document include what these analyzers find in it, and its `'@Ignore` annotations apply to them.
- After any module of a project or the workspace changes, the provider is sent the project's syntax trees again, once, without semantics (`HasSemantics` is `false`). Until then, its last answer is used.
- Semantics follow in further requests, only for analyzers that read them ([ReadsSemantics](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Diagnostics.IProjectModulesAnalyzer.html)). The answer to the trees names the phases wanted (`SemanticsFor`), and the provider is sent the project once for each, with the semantics.
- A provider whose answer has no `SemanticsFor`, such as one built on an RDCore.SDK before 0.6.2-alpha, is sent the project with its semantics in each phase. It is sent the trees alone the first time, and what it finds in them is not reported.
- When a request fails, what the provider found before stays, in the modules that did not change since, and the request is sent again the next time the project's diagnostics are asked for. A second failure in a row drops those findings. A provider whose first request for the trees fails, or fails twice in a row, is treated as one with no `SemanticsFor`.
- A module whose findings changed while its text did not is published again to a client that is pushed diagnostics, and a client that pulls is asked to pull again. A finding that is gone is cleared from its module.
- A module that several projects list has the findings of the project that loaded it first.

## Result Identity and Staleness

The diagnostic report's `resultId` is of the document's in-memory version and of the workspace it is in (`v3.12`). The findings of a module whose text did not change change with what the other modules declare: a procedure another module calls, removed, makes the call an error. So the workspace has a generation, which moves whenever a change can change what is found out about a module that did not change - a module whose declarations changed, a module that is gone, a reload of the project, a change of the live settings ([**RD-VBAL §2.0.2**](rd-vbal.2.0.2.client-server-capabilities.md#refreshing-what-the-client-shows)). A `previousResultId` that still matches both is answered with a `RelatedUnchangedDocumentDiagnosticReport`, and the language server computes nothing.

Diagnostic results are staleness-gated:

1. The document version, and the workspace's generation, are captured before the diagnostics fan-out.
2. The version is re-checked after the fan-out.
3. A report that raced a later edit is dropped rather than returned, and the pull is answered `ServerCancelled` (-32802) with `retriggerRequest: true`, which the client asks again after. No report is made of text that is not there any more: its `resultId`, sent again, would be answered `unchanged` for findings the client never had.

## The document of an RDForms form

The `.xaml` document of an RDForms form is not a module, and has findings of its own: those about the names of its controls (`RDC01001`, `RDC01002`). A client pulls them as it pulls a module's.

- Only RDCore.Diagnostics is asked. The `rdcore/diagnostics/document` request carries the form (`Designer`), with no syntax tree and no semantics.
- The form is that of the text the client has open, saved or not, or of the saved file. A text that is not a form yet, such as one with a half-typed tag, has no findings.
- The `resultId` is of that text, the disabled codes and the settings of the extensions. A change of another document does not have the form analyzed again.
- `'@Ignore` and `'@IgnoreModule` are annotations of code, and suppress nothing in the document. A name is allowed, or the code disabled, by a setting.

> [!NOTE]
> **Not implemented.** A client that is pushed diagnostics is not sent those of the document of a form.

## Start-up

Loading the workspace asks no provider for the diagnostics of its modules. What happens once it is loaded depends on the client:

- A client that pulls diagnostics is asked to pull them again, if it supports `workspace/diagnostic/refresh`.
- A client that is pushed diagnostics is sent those of the documents it has open. If a provider declares `DiagnoseProjectModules`, each project is also analyzed once, and the diagnostics of every module with a finding from that analysis are published, whether the module is open or not.
