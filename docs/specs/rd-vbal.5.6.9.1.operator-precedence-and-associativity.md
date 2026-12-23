# 5.6.9.1 Operator Precedence and Associativity

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.1** Operator Precedence and Associativity](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/24cb214a-ef26-4e36-973d-43f715c8b127).

The grammar (`VBAParser.g4`) gives the operators this precedence, highest first:

|Level|Operators|
|---|---|
|1|`^`|
|2|Unary `-`|
|3|`*`, `/`|
|4|`\`|
|5|`Mod`|
|6|`+`, `-`|
|7|`&`|
|8|`=`, `<>`, `<`, `>`, `<=`, `>=`, `Like`, `Is`|
|9|`Not`|
|10|`And`|
|11|`Or`|
|12|`Xor`|
|13|`Eqv`|
|14|`Imp`|

- Operators of one level associate to the left: `2 ^ 3 ^ 2` is `64`.
- Parentheses group. A unary `+` is not an operator ([**RD-VBAL §5.6.9.3.2** + Operator](rd-vbal.5.6.9.3.arithmetic-operators.md#56932--operator)).
