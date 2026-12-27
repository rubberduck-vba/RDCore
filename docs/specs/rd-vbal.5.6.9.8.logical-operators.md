# 5.6.9.8 Logical Operators

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8** Logical Operators](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/2d70780d-6e99-47d6-9759-2b3a46b8e862).

## Runtime Semantics

Logical operators compute bitwise in the effective integral type. A `Boolean` effective type is computed bitwise over
its `-1`/`0` representation.

A logical operator with a `Variant` operand is declared `Variant`, and its result is held in a `Variant`: compared with a
`Variant` `String`, `v Or 255` ranks below it whatever its value
([**RD-VBAL §5.6.9.5** An expression over a Variant](rd-vbal.5.6.9.5.relational-operators.md#an-expression-over-a-variant)).

A floating-point, fixed-point, `String` or `Date` operand is taken as a `Long`, or as a `LongLong` beside a `LongLong`. Two `Null` operands give `Null`.

See [**RD-VBAL §5.6.9.2** Simple Data Operators](rd-vbal.5.6.9.2.simple-data-operators.md) for the evaluation
pipeline and computation in the effective type.

## 5.6.9.8.1 Not Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.1** Not Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/16b00902-24c6-4b52-937e-61fae205557f).

|Operand's value type|Result|
|---|---|
|`Byte`, `Integer`, `Long`, `LongLong`|Every bit inverted, in the operand's type.|
|`Boolean`|The other `Boolean`.|
|`Empty`|As the `Integer` 0.|
|Floating-point, fixed-point, `String`, `Date`|As a `Long`.|
|`Null`|`Null`|

## 5.6.9.8.2 And Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.2** And Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/d53142ee-9ac2-4ecf-bc24-d7167b806eb3).

The result has the bits set in both operands. With one `Null` operand:

|The other operand|Result|
|---|---|
|0, `False` or `Empty`|0, `False`, or the `Integer` 0 for `Empty`|
|Any other value|`Null`|

## 5.6.9.8.3 Or Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.3** Or Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/8067b684-0a62-4860-840e-4a20abc10c02).

The result has the bits set in either operand. With one `Null` operand:

|The other operand|Result|
|---|---|
|0, `False` or `Empty`|`Null`|
|Any other value|That value|

**RD-VBA differs from MS-VBAL:** MS-VBAL gives the operand itself for every value. MS-VBA gives `Null` for zero (observed in Excel).

## 5.6.9.8.4 Xor Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.4** Xor Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/dbbcec62-3c82-4fde-ac28-af1503954000).

The result has the bits set in exactly one operand. A `Null` operand gives `Null`.

## 5.6.9.8.5 Eqv Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.5** Eqv Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/0ac9d786-ab11-4fe7-bcbb-46a7d4707aaa).

The result has the bits set where the two operands agree. A `Null` operand gives `Null`.

## 5.6.9.8.6 Imp Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.8.6** Imp Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/9d1d4bb9-7e95-4d53-8f3c-b696e4924b56).

The result has the bits of `(Not left) Or right`. With one `Null` operand:

|Operands|Result|
|---|---|
|Every bit of the left is set (-1, `True`, or a `Byte` 255), right is `Null`|`Null`|
|Left has a bit that is not set, right is `Null`|`left Imp 0`|
|Left is `Null`, right is not zero|The right operand|
|Left is `Null`, right is zero, `False` or `Empty`|`Null`|

**RD-VBA differs from MS-VBAL:** MS-VBAL gives 0 for a `Byte` 255 on the left of a `Null`. MS-VBA gives `Null` (observed in Excel).
