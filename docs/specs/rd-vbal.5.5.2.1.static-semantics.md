# 5.5.2.1 Static semantics

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.5.2.1** Static semantics](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/53f9bdd4-5759-45fb-b13d-57e3445bde6d).

The value and the destination must each be declared as a class, `Object` or `Variant`. Any other pair is a compile error:

|Destination|Value|Compile error|
|---|---|---|
|A number, `String`, `Boolean` or `Date`|Any|[`VBC09347`](../diagnostics/vbc09347.md) Object required|
|`Variant`|Not a class, `Object` or `Variant`|`VBC09347` Object required|
|A class or `Object`|Not a class, `Object` or `Variant`|[`VBC09310`](../diagnostics/vbc09310.md) Type mismatch|

- The errors are the ones MS-VBA reports (observed in Excel).
- A declared type that is not known is not refused.
- Whether one class implements the other is a run-time question ([**RD-VBAL §5.5.2.2** Runtime semantics](rd-vbal.5.5.2.2.runtime-semantics.md), error 13). How the two classes relate is stated on the value as a fact, for analyzers.

## Implementation

|Type|Role|
|---|---|
|`SetCoercionStaticSemantics`|The declared types of the value and the destination.|
|`StatementStaticSemanticsEvaluator`|Refuses a `Set` of a number, `String`, `Boolean` or `Date` variable before the value is looked at.|
