# Visual Basic expression compiler

Compiles the expressions a user enters while a Visual Basic program is stopped, as `CSharp.ExpressionEvaluator` does for C#.

| Files | Origin |
|---|---|
| `SharpDbg*.vb`, `Resources.vb`, the project, `PublicKey.snk` | SharpDbg's |
| everything else | `src/ExpressionEvaluator/VisualBasic/Source/ExpressionCompiler` of Roslyn 5.12.0 (MIT), taken unchanged, but for spaces at the ends of lines, from [MattParkerDev/roslyn@4a2d65952e](https://github.com/MattParkerDev/roslyn/commit/4a2d65952ee855f1590db2c210249c24c63409fd), the source of the C# packages SharpDbg uses |

Left out are the four files that connect it to Visual Studio's debugger engine (`VisualBasicExpressionCompiler`, `VisualBasicFrameDecoder`,
`VisualBasicInstructionDecoder`, `VisualBasicLanguageInstructionDecoder`).

It uses the compiler's internals, so on an update of the Roslyn packages replace the files by those of the same version.
Only `SharpDbg.Application` references it: the Android agent does not carry the Visual Basic compiler.
