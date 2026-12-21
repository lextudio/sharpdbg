Imports System.Collections.Immutable
Imports System.Reflection.Metadata
Imports System.Reflection.Metadata.Ecma335
Imports Microsoft.CodeAnalysis.ExpressionEvaluator
Imports Microsoft.CodeAnalysis.PooledObjects
Imports Microsoft.CodeAnalysis.VisualBasic.Symbols
Imports Microsoft.CodeAnalysis.VisualBasic.Symbols.Metadata.PE
Imports Microsoft.VisualStudio.Debugger.Clr
Imports Microsoft.VisualStudio.Debugger.Evaluation
Imports SharpDbg.Infrastructure.Debugger.ExpressionEvaluator.Compiler

Namespace Microsoft.CodeAnalysis.VisualBasic.ExpressionEvaluator

    ''' <summary>Compiles a Visual Basic expression for SharpDbg, whose interpreter runs the result as it does for C#.</summary>
    Public NotInheritable Class SharpDbgExpressionCompiler
        Implements IVisualBasicExpressionCompiler

        Public Function Compile(expression As String, assignmentTarget As String, scope As ExpressionScope) As ExpressionCompilation Implements IVisualBasicExpressionCompiler.Compile
            Dim blocks = scope.Modules.Select(
                Function(m) New MetadataBlock(New ModuleId(m.Mvid, m.Name), m.GenerationId, m.Metadata, m.Size)).ToImmutableArray()
            Dim compilation = AddRuntimeAccessAttributes(blocks.ToCompilation(Nothing, MakeAssemblyReferencesKind.AllAssemblies).
                AddReferences(MetadataReference.CreateFromImage(scope.IntrinsicMethods)))
            Dim moduleId = New ModuleId(scope.ModuleMvid, scope.ModuleName)
            Dim context = If(scope.MethodToken <> 0,
                EvaluationContext.CreateMethodContextFromPortable(compilation, scope.PdbReader, moduleId, scope.MethodToken, scope.ILOffset, scope.LocalSignatureToken),
                EvaluationContext.CreateTypeContext(compilation, moduleId, scope.TypeToken))

            Dim aliases = ImmutableArray.CreateBuilder(Of [Alias])()
            If scope.HasException Then
                aliases.Add(New [Alias](DkmClrAliasKind.Exception, "Error", "$exception", GetType(Exception).AssemblyQualifiedName, Guid.Empty, Nothing))
            End If
            For Each variable In scope.Variables
                aliases.Add(New [Alias](DkmClrAliasKind.Variable, variable.Name, variable.Name, variable.AssemblyQualifiedTypeName, Guid.Empty, Nothing))
            Next

            Dim diagnostics = DiagnosticBag.GetInstance()
            Try
                Dim properties As ResultProperties = Nothing
                Dim result = If(assignmentTarget Is Nothing,
                    context.CompileExpression(expression, DkmEvaluationFlags.TreatAsExpression, aliases.ToImmutable(), diagnostics, properties, testData:=Nothing),
                    context.CompileAssignment(assignmentTarget, expression, aliases.ToImmutable(), diagnostics, properties, testData:=Nothing))
                Dim errors = diagnostics.AsEnumerable().Where(Function(d) d.Severity = DiagnosticSeverity.Error).ToList()
                If result Is Nothing OrElse errors.Count > 0 Then
                    Return ExpressionCompilation.Failed(String.Join("; ", errors.Select(Function(d) d.GetMessage())), errors.Select(Function(d) d.Id).ToList())
                End If
                Return New ExpressionCompilation(result.Assembly, result.TypeName, result.MethodName)
            Finally
                diagnostics.Free()
            End Try
        End Function

        ''' <summary>Lets the part of an expression that runs in the program, a lambda, use members that are not public.</summary>
        Private Shared Function AddRuntimeAccessAttributes(compilation As VisualBasicCompilation) As VisualBasicCompilation
            Dim attributes = String.Join(vbLf, compilation.ReferencedAssemblyNames.Select(
                Function(identity) $"<Assembly: Global.System.Runtime.CompilerServices.IgnoresAccessChecksTo(""{identity.Name}"")>"))
            Return compilation.AddSyntaxTrees(SyntaxFactory.ParseSyntaxTree(attributes & "
Namespace Global.System.Runtime.CompilerServices
    <Global.System.AttributeUsage(Global.System.AttributeTargets.Assembly, AllowMultiple:=True)>
    Friend NotInheritable Class IgnoresAccessChecksToAttribute
        Inherits Global.System.Attribute
        Public Sub New(assemblyName As String)
        End Sub
    End Class
End Namespace"))
        End Function

    End Class

    Partial Friend NotInheritable Class EvaluationContext

        ''' <summary>As <see cref="CreateMethodContext"/>, but from a portable PDB's metadata, or none, and not a symbol reader.</summary>
        Friend Shared Function CreateMethodContextFromPortable(
            compilation As VisualBasicCompilation,
            pdbReader As MetadataReader,
            moduleId As ModuleId,
            methodToken As Integer,
            ilOffset As Integer,
            localSignatureToken As Integer) As EvaluationContext

            Dim methodHandle = CType(MetadataTokens.Handle(methodToken), MethodDefinitionHandle)
            Dim currentFrame = compilation.GetMethod(moduleId, methodHandle)
            Dim containingModule = DirectCast(currentFrame.ContainingModule, PEModuleSymbol)
            Dim symbolProvider = New VisualBasicEESymbolProvider(containingModule, currentFrame)
            Dim metadataDecoder = New MetadataDecoder(containingModule, currentFrame)
            Dim localInfo = metadataDecoder.GetLocalInfo(
                If(localSignatureToken <> 0, CType(MetadataTokens.Handle(localSignatureToken), StandaloneSignatureHandle), Nothing))
            Dim debugInfo = If(pdbReader Is Nothing,
                MethodDebugInfo(Of TypeSymbol, LocalSymbol).None,
                MethodDebugInfo(Of TypeSymbol, LocalSymbol).ReadFromPortable(pdbReader, methodToken, ilOffset, symbolProvider, isVisualBasicMethod:=True))

            Dim reuseSpan = debugInfo.ReuseSpan
            Dim inScopeHoistedLocalSlots = If(debugInfo.HoistedLocalScopeRecords.IsDefault,
                GetInScopeHoistedLocalSlots(debugInfo.LocalVariableNames),
                debugInfo.GetInScopeHoistedLocalIndices(ilOffset, reuseSpan))
            Dim localNames = debugInfo.LocalVariableNames.WhereAsArray(
                Function(name) name Is Nothing OrElse Not name.StartsWith(GeneratedNameConstants.StateMachineHoistedUserVariableOrDisplayClassPrefix, StringComparison.Ordinal))

            Dim locals = ArrayBuilder(Of LocalSymbol).GetInstance()
            MethodDebugInfo(Of TypeSymbol, LocalSymbol).GetLocals(locals, symbolProvider, localNames, localInfo, Nothing, debugInfo.TupleLocalMap)
            GetStaticLocals(locals, currentFrame, methodHandle, metadataDecoder)
            locals.AddRange(debugInfo.LocalConstants)

            Return New EvaluationContext(
                New MethodContextReuseConstraints(moduleId, methodToken, 1, reuseSpan),
                compilation,
                currentFrame,
                compilation.GetSourceMethod(moduleId, methodHandle),
                locals.ToImmutableAndFree(),
                inScopeHoistedLocalSlots,
                debugInfo)
        End Function

    End Class

End Namespace
