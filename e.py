p='RDCore.Runtime/Execution/External/Scripting/ScriptingFileSystem.cs'
s=open(p,'rb').read().decode('utf-8')
old="        last = null;\r\n        if (Native(source) is not { } from"
assert s.count(old)==1
new=("        last = null;\r\n"
"        // the DeleteFolder check, for a folder written after a separator (KD7: D\\, D\\., D\\..). A name alone, as . or \"\", has no row.\r\n"
"        if (folders && source.IndexOfAny(Separators) >= 0 && FileMask.NamesNothing(source))\r\n"
"        {\r\n"
"            return VBRuntimeErrorId.PathNotFound;\r\n"
"        }\r\n\r\n"
"        if (Native(source) is not { } from")
open(p,'wb').write(s.replace(old,new).encode('utf-8'))
p='RDCore.Tests/Runtime/Files/FileSystemModuleTests.cs'
s=open(p,'rb').read().decode('utf-8')
a=s.index("    // CopyFolder has no row for these paths")
b=s.index("    // a FileSystemObject's file system, of a session")
open(p,'wb').write((s[:a]+s[b:]).encode('utf-8'))
