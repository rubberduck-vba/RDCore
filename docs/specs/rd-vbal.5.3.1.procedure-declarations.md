# 5.3.1 Procedure Declarations

This section corresponds to [**MS-VBAL §5.3.1** Procedure Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/227005ad-78fb-479f-8145-fa3b8b610386).

A procedure's result, the function result variable and the invocation are described in
[**RD-VBAL §5.3.1.6** Subroutine and Function Declarations](rd-vbal.5.3.1.6.subroutine-and-function-declarations.md), and the arguments in
[**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md).

## Private types in public members

A public member declared with a private type is [VBC09336](../diagnostics/vbc09336.md), in these cases:

|Module|Private `Enum`|Private user-defined type|
|---|---|---|
|Class module|Error|Error|
|Procedural module|Error|Valid|

A field of a public `Type` can be of a private `Enum` or user-defined type. A public variable of a class module that is a user-defined type
is [VBC09337](../diagnostics/vbc09337.md) instead.

**RD-VBA differs from MS-VBAL:** MS-VBAL also refuses a private user-defined type in a procedural module. **MS-VBA** accepts it, and so does
RD-VBA.

---
## In this section

|§|Title|MS-VBAL|
|---|---|---|
|5.3.1.1|[Procedure Scope](rd-vbal.5.3.1.1.procedure-scope.md)|[§5.3.1.1](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/d1bd9698-ff9d-4945-9518-ad6009e5544d)|
|5.3.1.2|[Static Procedures](rd-vbal.5.3.1.2.static-procedures.md)|[§5.3.1.2](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/125068ec-a57e-4296-843b-5d009169de2f)|
|5.3.1.3|[Procedure Names](rd-vbal.5.3.1.3.procedure-names.md)|[§5.3.1.3](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/209b3216-d3e1-4146-90a9-0ecf58becdcd)|
|5.3.1.4|[Function Type Declarations](rd-vbal.5.3.1.4.function-type-declarations.md)|[§5.3.1.4](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/486ff99d-57a7-4def-998e-be8edcbf7f2c)|
|5.3.1.5|[Parameter Lists](rd-vbal.5.3.1.5.parameter-lists.md)|[§5.3.1.5](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/78bcb344-4966-4401-bb55-72729790ebee)|
|5.3.1.6|[Subroutine and Function Declarations](rd-vbal.5.3.1.6.subroutine-and-function-declarations.md)|[§5.3.1.6](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/b9466587-f1b4-47f5-b34e-3af3398063f4)|
|5.3.1.7|[Property Declarations](rd-vbal.5.3.1.7.property-declarations.md)|[§5.3.1.7](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/d19bfeaa-cca6-43d8-9188-27355b8ee025)|
|5.3.1.8|[Event Handler Declarations](rd-vbal.5.3.1.8.event-handler-declarations.md)|[§5.3.1.8](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ddbb1c98-db2b-4d32-85f3-362c66fc04e0)|
|5.3.1.9|[Implemented Name Declarations](rd-vbal.5.3.1.9.implemented-name-declarations.md)|[§5.3.1.9](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/9e68b3a3-7c21-47ba-8621-2d03aebd83cf)|
|5.3.1.10|[Lifecycle Handler Declarations](rd-vbal.5.3.1.10.lifecycle-handler-declarations.md)|[§5.3.1.10](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/62bbe63e-379c-4dc0-8648-7d9050a2f396)|
|5.3.1.11|[Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)|[§5.3.1.11](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/1fb9af32-fc48-4c4f-998a-ed8047048ca5)|
