using RDCore.SDK.Model;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;

namespace RDCore.LanguageServer.Services.Refactoring;

// the instance-state pattern: a module's state held by the members of one private record, `Private Type T<Module>` and `Private this As T<Module>`, each read
// and written by a property named as its member (`this.Name`). Encapsulate Field writes it by default, and Generate From Use writes the stored properties of a
// module it creates with it.
internal static class InstanceState
{
    // the variable of the record.
    public const string Variable = "this";

    // the record's type: T and the name of the module.
    public static string HolderTypeOf(string module) => $"T{module}";

    // the record and its variable, each member written as it is declared (`Name As Long`).
    public static string Declarations(string holderType, IEnumerable<string> members, string newLine)
        => string.Join(newLine,
            [$"Private Type {holderType}", .. members.Select(member => $"    {member}"), "End Type", string.Empty, $"Private {Variable} As {holderType}"]);

    // the properties of a value: read and written through what holds it (`this.Name`, or a backing field), the way its type is assigned (MS-VBAL §5.4.3.8,
    // §5.4.3.9); a Get only when it is read-only. The parameter of a Let or a Set is named like neither the property nor what holds it. The type name of an
    // array is its element type's. The Get, and the Let and Set, are declared with the access modifiers given.
    public static string Properties(
        string name, VBType type, string typeName, string held, bool readOnly, (AccessModifier Read, AccessModifier Write) access, string newLine)
    {
        var (read, write) = (Keyword(access.Read), Keyword(access.Write));
        var value = new[] { "value", "newValue", "assigned" }.First(candidate
            => !string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase) && !string.Equals(candidate, held, StringComparison.OrdinalIgnoreCase));
        string[] get = type switch
        {
            VBClassType or VBObjectType => [$"    Set {name} = {held}"],
            VBVariantType => [$"    If IsObject({held}) Then", $"        Set {name} = {held}", "    Else", $"        {name} = {held}", "    End If"],
            _ => [$"    {name} = {held}"],
        };

        // an array is given as an array of its element type, and taken by reference: a parameter that is an array cannot be ByVal.
        var isArray = type is VBArrayType;
        var blocks = new List<string> { Block($"{read} Property Get {name}() As {typeName}{(isArray ? "()" : string.Empty)}", get) };
        if (!readOnly && type is not (VBClassType or VBObjectType or VBUserDefinedType or VBExternalUserDefinedType))
        {
            var parameter = isArray ? $"{value}() As {typeName}" : $"ByVal {value} As {typeName}";
            blocks.Add(Block($"{write} Property Let {name}({parameter})", [$"    {held} = {value}"]));
        }

        if (!readOnly && type is VBClassType or VBObjectType or VBVariantType)
        {
            blocks.Add(Block($"{write} Property Set {name}(ByVal {value} As {typeName})", [$"    Set {held} = {value}"]));
        }

        return string.Join(newLine + newLine, blocks) + newLine;

        string Block(string header, string[] body) => string.Join(newLine, [header, .. body, "End Property"]);
    }

    private static string Keyword(AccessModifier access) => access switch
    {
        AccessModifier.Friend => Tokens.Friend,
        AccessModifier.Private => Tokens.Private,
        _ => Tokens.Public,
    };
}
