# 5.6.3 Member Resolution

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.3** Member Resolution](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/5ef0cb6d-7cb3-4806-8edf-926a530b4b89).

A member of an object or of a `Variant` that cannot be resolved before the code runs is resolved by name at run time.

|The member is accessed on|Run-time error|
|---|---|
|`Nothing`|91 (Object variable or With block variable not set)|
|A `Variant` that holds neither an object nor a record|424 (Object required)|
|An object whose class has no member of the name|438 (Object doesn't support this property or method)|

The arguments of a call of a member are evaluated before the receiver's error is raised, and an error an argument raises is the one reported (observed in Excel).
