# 1.1.5 Extension Manifest

RDCore extensions are *discovered* by the *environment host* during the *composition* of the host environment. An extension is discovered from its *extension manifest*, `extension.manifest.json`.

The extension manifest is a small text file in a human-readable JSON serialized format. It describes the extension to the platform.

By default, the environment host may restrict capabilities requested by **unsigned or untrusted extensions**. Users may override these default restrictions through configuration or development modes.

> [!NOTE]
> **Not implemented.** A manifest is not signed. Its `FileHashes` bind it to the files of the extension's folder; nothing binds it to its publisher.

## 1.1.5.1 Schema

```json
{
    "Name": "string",
    "Title": "string",
    "Id": "string",
    "Version": "version-string",
    "Publisher": "string",
    "PublisherWebUrl": "url-string",
    "Description": "string",
    "FileHash": "string",
    "FileHashes": { "path": "string" },
    "Capabilities": [ { "Name": "string", "IsSupported": true } ],
    "DiagnosticPrefix": null,
    "SdkVersion": "version-string",
    "RuntimeIdentifier": "string",
    "Settings": [ { "Key": "string", "Kind": 0, "Choices": [], "Minimum": null, "Maximum": null, "Reach": 0, "IsTrustSensitive": false } ],
    "SettingDescriptions": { "en": { "key": "string" }, "fr": { "key": "string" } }
}
```

|Attribute|Description|
|---|---|
|`Name`|The file name of the extension executable (.exe). The executable is located in the same folder as the manifest file.|
|`Title`|The *friendly name*, or *title*, of the extension. It **must** match the name of the folder the manifest is located in.|
|`Id`|The stable identifier of the extension. A manifest that has no `Id` takes its `Title`.|
|`Version`|A *semantic version* string minimally identifying the **Major.Minor.Build** version of the extension. It **must** match the assembly file version of the extension executable (.exe) file.|
|`Publisher`|The name of the publisher (copyright holder) of the extension.|
|`PublisherWebUrl`|A reasonably short website URL provided by the publisher.|
|`Description`|A short description of the extension.|
|`FileHash`|The Base64-encoded `SHA512` file hash of the extension executable (.exe) file. It **must** be identical to the file hash of the discovered extension executable (.exe).|
|`FileHashes`|The Base64-encoded `SHA512` file hash of each file of the extension's folder, the executable among them, by its path relative to the folder with `/` between its folders, recorded by `rdc.exe describe-ext`. Every file but the manifest is listed. The folder **must** hold exactly these files, each with its hash ([`ExtensionFileHashes`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Platform.ExtensionFileHashes.html)).|
|`Capabilities`|The platform capabilities the extension advertises, recorded by `rdc.exe describe-ext`. Each entry names a capability (`Name`) and whether it is supported (`IsSupported`, `true` by default). The host ignores an entry whose `IsSupported` is `false`.|
|`DiagnosticPrefix`|The three-letter prefix of the extension's diagnostic codes, recorded by `rdc.exe describe-ext` from the extension's [`DiagnosticPrefixAttribute`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.DiagnosticPrefixAttribute.html) ([**RD-VBAL §1.1.4** Declaring a Prefix](rd-vbal.1.1.4.core-diagnostics.md#declaring-a-prefix)). `null` for none.|
|`SdkVersion`|The version of `RDCore.SDK` the extension was built against, recorded by `rdc.exe describe-ext` from the extension assembly's reference to `RDCore.SDK`. `null` when the manifest does not say.|
|`RuntimeIdentifier`|The runtime identifier the extension was published for, such as `win-x64`, recorded by `rdc.exe describe-ext --rid`. `null` when the manifest does not say. A platform whose `rdcore.json` names its system installs only a package whose manifest names the same one (`rdc install <package>`).|
|`Annotations`|The annotations the extension provides ([`AnnotationDeclaration`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Annotations.AnnotationDeclaration.html)), recorded by `rdc.exe describe-ext` from the extension's [`ExtensionAnnotationsAttribute`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Annotations.ExtensionAnnotationsAttribute.html): each annotation's name, its aliases, what it annotates, its parameters and whether it repeats. The platform takes them from the manifest without starting the extension ([`AnnotationCatalogue`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Annotations.AnnotationCatalogue.html)). Empty for an extension that provides none.|
|`AnnotationDescriptions`|The description of each annotation, by its name, and of each of its parameters, by the annotation's name and the parameter's joined by `_`, in each language of the platform, by its two-letter name.|
|`Settings`|The settings the extension is configured with ([`SettingDescriptor`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Server.Configuration.SettingDescriptor.html)), recorded by `rdc.exe describe-ext` from the extension's [`ExtensionSettingsAttribute`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.ExtensionSettingsAttribute.html). A client offers them to a user without starting the extension ([**RD-VBAL §2.3.3** Configuration](rd-vbal.2.3.3.configuration.md)). Empty for an extension that has none.|
|`SettingDescriptions`|The description of each setting, by its key, in each language of the platform, by its two-letter name. A description in a language the platform has none in is the first language's (`en`).|
|`Libraries`|The libraries the extension provides to RD-VBA, recorded by `rdc.exe describe-ext` from the extension's [`ProvidesLibraryAttribute<TFactory>`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Libraries.ProvidesLibraryAttribute-1.html) attributes. Each entry names the library (`Name`), its description file (`Description`), the assembly of its factory (`Assembly`) and the factory's type (`Factory`), with paths relative to the extension's folder, and the `RDCore.SDK` that assembly was built against (`SdkVersion`). A project that references the library by name binds to its symbols, and the environment host runs its calls through the extension's provider. A core library of the same name is the one a project binds to. Empty for an extension that provides none.|
|`PlatformServices`|The services of the platform the extension asks the language server for, recorded by `rdc.exe describe-ext` from the extension's [`UsesPlatformServiceAttribute<TService>`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.UsesPlatformServiceAttribute-1.html) attributes: `RunProcedures` (`rdcore/run/open`, `execute`, `close`), `StaticSemantics` (`rdcore/static/letCoercion`) and `WorkspaceModules` (`rdcore/workspace/modules`). The language server refuses a request of a service the extension does not declare.|
|`Verbs`|The commands the extension contributes to `rdc`, recorded by `rdc.exe describe-ext` from the extension's [`ProvidesCliVerbAttribute<TVerb>`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.Commands.ProvidesCliVerbAttribute-1.html) attributes: each verb's name, its aliases, its summary in each language of the platform, and where its workspace comes from. `rdc` offers them when the extension declares the `CliCommand` capability ([The shell and the rdc commands](../rdc.md)).|
|`ClientRequests`|The protocols of the extension's own that the language server relays between a client and the extension, recorded by `rdc.exe describe-ext` from the extension's [`ProvidesClientRequestsAttribute`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.ProvidesClientRequestsAttribute.html) attributes. Each entry names the prefix of the protocol's methods (`Prefix`, such as `rdcore/test/`), the requests a client sends the extension (`Requests`), the notifications a client sends it (`ClientNotifications`) and the notifications it sends a client (`Notifications`), each by its full method name. A client's request reaches the extension once the workspace is defined in the environment host and the edits made before the request are loaded. A method under no extension's prefix is answered `MethodNotFound`. Empty for an extension that declares none.|

`Name`, `Title`, `Version`, `Publisher`, `PublisherWebUrl`, `Description`, `FileHash` and `Capabilities` are required. A manifest that is not valid JSON,
or that lacks one of them (such as a manifest that has a `Signature` and no `FileHash`), is logged and describes no extension: the extension is not
started. `rdc.exe describe-ext --overwrite` writes the manifest again.

`rdc.exe describe-ext` writes no manifest, and exits 1, when the extension's `SdkVersion` is one the platform does not load (`IncompatibleSdk`, below). An existing manifest is left as it was.

An extension declares a capability so that `rdc.exe describe-ext` records it in the extension's manifest:

|Capability|Purpose|See|
|---|---|---|
|[CliCommand](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Client.CliCommand.html)|The extension contributes `rdc.exe` command-mode verbs.|[**RD-VBAL §2.0.2** Client/Server Capabilities](rd-vbal.2.0.2.client-server-capabilities.md)|
|[DiagnoseDocument](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Client.DiagnoseDocument.html)|The extension is a *diagnostics provider*.|[**RD-VBAL §2.6.5** Diagnostics Pipeline](rd-vbal.2.6.5.diagnostics-pipeline.md)|

## 1.1.5.2 Validation

An extension manifest discovered under the platform's `./extensions` folder must be validated by the host before the extension can be authorized to execute. Validation occurs in layers, and helps ensure that only *trusted extensions* are allowed to run.

|Condition|Validation flag|
|---|---|
|The *platform extension configuration* does not explicitly list the extension's `Title` as `Allowed`.|`NotAllowed`|
|The platform extension configuration explicitly lists the extension's `Title` as `Blocked`.|`Blocked`|
|The `Title` in the extension manifest mismatches the folder location the manifest was discovered in.|`LocationMismatch`|
|The extension executable (.exe) named in the manifest is not found in the same folder as the manifest file.|`FileNotFound`|
|The `FileHash` in the manifest mismatches the `SHA512` file hash of the extension executable (.exe).|`FileHashMismatch`|
|The `SdkVersion` in the manifest is missing, or is not compatible with the `RDCore.SDK` the platform runs with: another minor version before 1.0, or another major version from 1.0.|`IncompatibleSdk`|
|The manifest's `Annotations` are not valid: two share a name or an alias, one is not well formed, or `AnnotationDescriptions` describes an annotation or a parameter that none of them declares.|`InvalidAnnotations`|
|The extension's folder does not hold exactly the files its manifest's `FileHashes` lists, each with its hash: a file is missing, changed or not listed, or the manifest lists none. `rdc.exe describe-ext --overwrite` lists them again.|`ContentMismatch`|

The validation flags are documented by [ExtensionValidationFlags](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.ExtensionValidationFlags.html).

A valid extension is still not started when its `DiagnosticPrefix` is not its own: not three letters `A` to `Z`, one of the language's own (`VBC`, `VBR`, `VBA`), `RDC` for an extension other than the core extension, or a prefix other than `RDX` that another extension also declares ([**RD-VBAL §1.1.4** Declaring a Prefix](rd-vbal.1.1.4.core-diagnostics.md#declaring-a-prefix)).

An extension runs without the protocol of a `ClientRequests` entry when the entry's prefix is not of the form `rdcore/<name>/`, or is under or over the prefix of one of the platform's own methods ([`ClientRequestPrefixes`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Extensibility.ClientRequestPrefixes.html)) or of an extension discovered before it, and when the entry names a method twice or a method that is not under its prefix. The language server's log says why.

The environment host may prompt to allow discovered extensions that do not appear in the platform extension configuration. Whether the host prompts to allow, or automatically blocks, non-configured extensions depends on the host implementation.

If the validation result is `NoFlags`, the host may:

1. configure a *client host* for the extension server;
2. start the extension server's executable process;
3. initiate the LSP connection handshake and capabilities exchange with the extension server (see [**RD-VBAL §2.0.2** Client/Server Capabilities](rd-vbal.2.0.2.client-server-capabilities.md)).

> [!TIP]
> To facilitate building *platform extensions*, the `rdc.exe` host may be configured to allow unsigned extension builds using the `--unsafe-dev-mode` command-line flag.
