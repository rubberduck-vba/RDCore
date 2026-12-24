# 5.3.1.4 Function Type Declarations

This section corresponds to [**MS-VBAL §5.3.1.4** Function Type Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/486ff99d-57a7-4def-998e-be8edcbf7f2c).

The result of a `Function`, a `Property Get` or a `Declare`'s `Function` can be an array: a trailing `()` on its `As` clause, as in
`Function F() As Long()`. Anywhere else, that `()` is a syntax error
([**RD-VBAL §5.2.3.1.3** Array Dimensions and Bounds](rd-vbal.5.2.3.module-declarations.md#52313-array-dimensions-and-bounds)).
