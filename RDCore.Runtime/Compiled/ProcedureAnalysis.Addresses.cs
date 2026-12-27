using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Compiled;

// what compiled code does otherwise in address mode, where native code reads and writes a variable at an address the program was given (VarPtr, StrPtr),
// kept by any procedure and used by any call of a Declare: a variable whose address may be given is in its cell whenever native code runs.
internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// Whether <paramref name="session"/> gives addresses of the process's own memory (address mode, <see cref="SessionStorage.GivesProcessAddresses"/>).
    /// </summary>
    /// <param name="session">The session.</param>
    public static bool GivesAddresses(IRuntimeSession session) => session.Storage is SessionStorage { GivesProcessAddresses: true };

    // the String variables of the activation given to a call by their name, in address mode: none is held in an appender.
    private readonly HashSet<int> _givenTexts = [];

    // whether the cell of a String holds what it is assigned at once, never an appender: a parameter by reference, and a String whose address may be given.
    private bool IsWrittenAtOnce(int slot) => IsPassedByReference(slot) || _givenTexts.Contains(slot);

    // the Strings whose address may be given, found before any instruction is analyzed: an append may come before the call. A call compiled code makes is
    // one too, whose callee may give the address of its parameter.
    private void FindGivenTexts(InstructionList list)
    {
        if (!GivesAddresses(_session))
        {
            return;
        }

        foreach (var name in list.Items.SelectMany(static instruction => SessionAddressSites.NamesGivenToCalls(instruction.Node)))
        {
            if (Bind(name) is BoundVariable variable && TextSlotOf(variable) is { } slot)
            {
                _ = _givenTexts.Add(slot);
            }
        }
    }

    // the scalar variables given to a call the interpreter makes, which may take their address, held in cells for the whole activation; one passed by
    // reference to a call compiled code makes is in a cell already (CallOf). A field is always in its cell. The result variable of the function has no such
    // cell: the body that gives it is the interpreter's.
    private void HoldGivenVariables(InstructionList list)
    {
        if (!GivesAddresses(_session))
        {
            return;
        }

        foreach (var step in Steps.Where(static step => step is SteppedStep or SupportCallStep or WithStep or ForEachOpenStep or ArrayStatementStep))
        {
            foreach (var name in SessionAddressSites.NamesGivenToCalls(list.Items[step.Offset].Node))
            {
                switch (Bind(name))
                {
                    case BoundVariable { Slot: { } slot } when ReferenceEquals(slot.Layout, _layout) && _slots.ContainsKey(slot.Index):
                        _ = _cellSlots.Add(slot.Index);
                        break;
                    case BoundName { Symbol: var function } when IsOwnFunction(function):
                        Refuse(IneligibilityKind.ResultGivenToCall, name.IdentifierName, name.SourceLocation);
                        return;
                }
            }
        }
    }
}
