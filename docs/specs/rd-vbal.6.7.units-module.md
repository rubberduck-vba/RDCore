# 6.7 RDForms Units Module

> [!NOTE]
> This section is RD-VBAL's own. MS-VBAL has no section for the libraries of forms.

`Units` is a module of the `RDForms` library whose functions convert a length between pixels and twips, points or inches. A project has it when it has an
RDForms form or a reference to `RDForms`. Its functions are written `TwipsToPixels`, `Units.TwipsToPixels` or `RDForms.Units.TwipsToPixels`.

## Functions

Each function takes one `Double` by value and returns a `Double`. A pixel is 1/96 inch.

|Function|Argument|Result|
|---|---|---|
|`TwipsToPixels`|`Twips`|`Twips / 15`|
|`PixelsToTwips`|`Pixels`|`Pixels * 15`|
|`PointsToPixels`|`Points`|`Points / 0.75`|
|`PixelsToPoints`|`Pixels`|`Pixels * 0.75`|
|`InchesToPixels`|`Inches`|`Inches * 96`|
|`PixelsToInches`|`Pixels`|`Pixels / 96`|

- A result is not rounded: `TwipsToPixels(100)` is `6.66666666666667`.
- An argument is converted to `Double` as for any `ByVal` parameter: `Empty` is `0`, and a `String` that is not a number raises `13`.
- A result past what a `Double` holds raises error `6`, Overflow.
- A call needs no form and no RDForms process.

## Implementation

|Type or member|Role|
|---|---|
|`UnitsCallProvider`|Answers the functions of `Units`.|
|`LengthUnits`|The conversions, of RDCore.SDK.|
