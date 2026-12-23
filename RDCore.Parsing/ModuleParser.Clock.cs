namespace RDCore.Parsing;

public partial class ModuleParser
{
    /// <summary>
    /// Tells the current year, which a date literal with no year is in (<strong>RD-VBAL §3.2.0.3</strong>): the system's clock, unless a test sets its own.
    /// </summary>
    /// <remarks>
    /// It is set as the parser is made, and is no parameter of a constructor, as <see cref="RuleDepthCeiling"/> is not.
    /// </remarks>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
}
