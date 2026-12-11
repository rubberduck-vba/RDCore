# 2.3 Application Host

> [!NOTE]
> This specification may be incomplete at this time.

The **RDCore** platform shall provide, with the `rdc.exe` CLI client, the ability to _compose, host, analyze, run, and debug_ any **RD-VBA** application.

The _environment host_ composes an application and runs it in an _execution session_
([**RD-VBAL §2.3.1** Composition Root](rd-vbal.2.3.1.composition-root.md)). At any point in time, the host
environment is in one of the modes described in [**RD-VBAL §2.3.2** Mode / State](rd-vbal.2.3.2.mode-state.md). Every component is configured as
[**RD-VBAL §2.3.3** Configuration](rd-vbal.2.3.3.configuration.md) describes: from what it was deployed with, and what its user set.
A program's calls to the outside world are made in a process of their own, the external host
([**RD-VBAL §2.3.4** External Host](rd-vbal.2.3.4.external-host.md)).
