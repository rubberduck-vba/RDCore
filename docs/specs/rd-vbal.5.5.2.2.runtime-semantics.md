# 5.5.2.2 Runtime semantics

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.5.2.2** Runtime semantics](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/bdd2d85a-3236-4381-b289-002bf0bf8ffd).

Set-coercion is evaluated by `SetCoercionRuntimeSemantics`, through `ISetCoercionRuntimeSemantics`.

|Construct|Set-coercion entry point|See|
|---|---|---|
|`Set` statement|The same direct entry point that `WithStatementRuntimeSemantics` uses for its own `With`-target coercion, not the operator pipeline.|[**RD-VBAL §5.4.3.9** Set Statement](rd-vbal.5.4.3.9.set-statement.md)|
|Class-valued `With` target|Set-assigned through `ISetCoercionRuntimeSemantics`.|[**RD-VBAL §5.4.2.21** With Statement](rd-vbal.5.4.2.21.with-statement.md)|

Set-coercion does not dispatch to per-destination-type strategies, so it does not need the operator pipeline.
Let-coercion, by contrast, dispatches to a per-destination-type strategy; see
[**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md).


## 5.5.2.2.1 Set-coercion to and from a class or Object or Nothing

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.5.2.2.1** Set-coercion to and from a class or Object or Nothing](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/83404cf0-9a0f-49f5-93bd-eb4c473492c5).

`SetCoercionRuntimeSemantics` unwraps a `Variant` that wraps an object before its
[VBObjectValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBObjectValue.html) pattern-match. The unwrap is recursive,
because a `Variant` may wrap another `Variant`.

> A [VBVariantValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBVariantValue.html)'s `TypeInfo` mirrors its wrapped
> value's, but the instance remains a `VBVariantValue`: without the unwrap, the pattern-match would see the box
> instead of the object
> ([**RD-VBAL §5.5.1.2.12** Let-coercion to Variant](rd-vbal.5.5.1.2.runtime-semantics.md#551212-let-coercion-to-variant)).

An object is of the destination's class when [`TypeOf ... Is`](rd-vbal.5.6.7.typeof-is-expressions.md) answers `True` for that class, and a library's
`IUnknown` takes any object. An object of a form's class is also of its library's form class: a VB6 form is a `VB.Form`, a UserForm is an
`MSForms.UserForm`, and an RDForms form is an `RDForms.Form`. Set-coercing any other object is run-time error 13 (Type mismatch).


## 5.5.2.2.2 Set-coercion to and from non-object types

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.5.2.2.2** Set-coercion to and from non-object types](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/9a2eb890-a7c8-4f10-b86c-3ec77a564294).

A value that is not an object reference, Set-coerced to a class or to `Object`, is run-time error 424 (Object required).
