# 5.6.1 Expression Classifications

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.1** Expression Classifications](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/4d999406-a0ab-4f45-a8ef-03d10f911740).

RD-VBA carries no classification on an expression. It follows from what the expression's names bind: a variable, constant or Enum member, a property, a function or a subroutine, a project, a procedural module or an Enum type, or nothing that is known before the code runs.

A name that is no value, where one is expected, is a compile error: see [**RD-VBAL §5.6.10** A Name That Is No Value](rd-vbal.5.6.10.simple-name-expressions.md#a-name-that-is-no-value).
