# Disabling a Diagnostic
<sup>_Ce document est disponible en [français](disabling-diagnostics.fr.html)_</sup>

A diagnostic you do not want to see can be turned off by its code. RDCore then stops reporting it, and the analyzer that finds it skips that work. The
codes you disable are a setting of yours, `Analysis.DisabledDiagnostics`, and apply to every workspace you open.

The diagnostics of the RDCore analyzers (`RDC`) and of an extension's analyzers can be disabled. A compile error (`VBC`) or a run-time error (`VBR`, `VBA`)
cannot: code that has one does not compile, or stops when it runs, whatever the settings say.

## With a quick fix

A diagnostic that can be disabled comes with two quick fixes, after its other fixes:

- **Disable RDC01001 in every workspace** adds the code to your list.
- **Disable RDC01001 in this workspace** adds the code to the workspace's list ([For one workspace](#for-one-workspace)).

In the shell, `DUCKY` offers them with the other actions for a line; in an editor, they are among the diagnostic's quick fixes.

## With CONFIG

`CONFIG` sets the whole list at once, as codes separated by commas:

```text
CONFIG Analysis.DisabledDiagnostics RDC01001, RDC01002
```

- `CONFIG Analysis.DisabledDiagnostics` shows the codes you disabled.
- To enable one code again, set the list without it.
- `CONFIG RESET Analysis.DisabledDiagnostics` enables them all again.

A code that cannot be disabled is refused. `rdc config` sets the same list from a command line.

## When it takes effect

At once, while the platform runs: the next analysis of a document leaves the disabled codes out, and the diagnostics already shown are refreshed. A list
set with `rdc config`, with no platform running, applies when the platform next starts.

## For one workspace

A workspace can disable codes of its own, in the `Configuration` section of the `appsettings.json` at its root:

```json
{
  "Configuration": {
    "Analysis": { "DisabledDiagnostics": [ "RDC01001" ] }
  }
}
```

Whoever opens the workspace has these codes disabled as well as their own: the workspace's list adds to theirs and takes nothing from it. The platform reads
the file when it starts; a code added with the quick fix **Disable RDC01001 in this workspace** is disabled at once.

## In the source

Code written for legacy Rubberduck can keep its `'@Ignore` and `'@IgnoreModule` annotations. They are deprecated, since settings turn diagnostics off,
and RDCore reads them as a suppression of the codes they list:

```vba
'@IgnoreModule ProcedureNotUsed, RDC01001
```

- In a file of one module, either annotation covers the whole file, wherever it is written.
- In a file of `Class` and `Module` blocks, either annotation written on the comment lines directly above a block's header covers that block's
  module. Elsewhere, `'@IgnoreModule` covers the module it is written in, and `'@Ignore` covers nothing.
- An annotation with no argument covers every code that can be disabled. A compile error or a run-time error is still reported.
- A comment after either annotation starts with a colon: `'@Ignore RDC01001 : legacy code`. With text after it and no colon, the annotation covers
  nothing, and [`RDC00425`](diagnostics/rdc00425.md) is reported.

The analyzers still run, and only their findings for those codes are left out. An argument that names nothing is
[`RDC00418`](diagnostics/rdc00418.md). See [**RD-VBAL §2.6.4** Suppression](specs/rd-vbal.2.6.4.rubberduck-core-diagnostics.md#suppression) for the
rules.

See [Diagnostics](diagnostics/index.md) for the codes, and
[**RD-VBAL §2.3.3** Configuration](specs/rd-vbal.2.3.3.configuration.md#disabled-diagnostics) for the setting.

---
[ACCUEIL](index.fr.md) • [HOME](index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.md) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.md) | [**RD-VBAL**](specs/rd-vbal.md) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)
