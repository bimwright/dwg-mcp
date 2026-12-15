using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Scripting;

namespace Bimwright.Dwg.Scripting
{
    // The boundary uses only shared runtime types. Autodesk globals stay in the host assembly.
    public static class ScriptEngine
    {
        public static string Validate(string code)
        {
            var syntax = CSharpSyntaxTree.ParseText(code, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script));
            if (syntax.GetRoot().DescendantNodes(descendIntoTrivia: true).Any(n => n.IsKind(SyntaxKind.LoadDirectiveTrivia)))
                return "send_code does not support #load; provide the complete synchronous snippet inline.";
            if (syntax.GetRoot().DescendantTokens().Any(t => t.IsKind(SyntaxKind.AwaitKeyword) || t.IsKind(SyntaxKind.AsyncKeyword)))
                return "send_code requires synchronous code; async/await is not supported. Keep AutoCAD API calls on the calling thread.";
            return null;
        }

        public static (object Value, string Error) Evaluate(
            string code, object globals, Assembly[] assemblies, string[] imports, CancellationToken cancellationToken)
        {
            var options = Options(globals.GetType(), assemblies, imports, out _);
            try
            {
                return (CSharpScript.EvaluateAsync(code, options, globals, globals.GetType(), cancellationToken)
                    .GetAwaiter().GetResult(), null);
            }
            catch (CompilationErrorException ex)
            {
                return (null, "compile error: " + string.Join("\n", ex.Diagnostics));
            }
        }

        /// <summary>
        /// Compiles an interactive C# script to PE/PDB bytes while preserving all CSharpScript
        /// semantics (top-level statements, bare trailing expressions, Globals fields, "script" PDB).
        /// Callers execute the emitted bytes inside a collectible AssemblyLoadContext (.NET 8+)
        /// or a bounded cache (net48).
        /// </summary>
        public static Dictionary<string, object> Compile(
            string code, Type globalsType, Assembly[] assemblies, string[] imports, CancellationToken token)
            => CompileSource(code, new Dictionary<string, string[]>(StringComparer.Ordinal) { ["script"] = ScriptExcerpt.SplitLines(code) },
                mapSources: false, globalsType, assemblies, imports, token);

        /// <summary>
        /// Q9 / 9.2: refuses module source that could run code or load files before the script:
        /// #load/#r/#line directives, async/await, and top-level statements or fields. Modules hold
        /// types, delegates and methods only. Returns null when every module is acceptable.
        /// </summary>
        public static string ValidateModules(string[] names, string[] codes)
        {
            for (var i = 0; i < names.Length; i++)
            {
                var source = "module:" + names[i];
                var root = CSharpSyntaxTree.ParseText(codes[i], CSharpParseOptions.Default.WithKind(SourceCodeKind.Script)).GetCompilationUnitRoot();
                var directive = root.DescendantNodes(descendIntoTrivia: true).FirstOrDefault(n => n.IsKind(SyntaxKind.LoadDirectiveTrivia)
                    || n.IsKind(SyntaxKind.ReferenceDirectiveTrivia) || n.IsKind(SyntaxKind.LineDirectiveTrivia)
                    || n.IsKind(SyntaxKind.LineSpanDirectiveTrivia));
                if (directive != null)
                    return "SCRIPT_COMPILE_FAILED: " + source + " line " + Line(directive) + ": modules cannot use #load, #r or #line directives.";
                var asyncToken = root.DescendantTokens().FirstOrDefault(t => t.IsKind(SyntaxKind.AwaitKeyword) || t.IsKind(SyntaxKind.AsyncKeyword));
                if (asyncToken.RawKind != 0)
                    return "SCRIPT_COMPILE_FAILED: " + source + " line " + (asyncToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1)
                        + ": modules must be synchronous; async/await is not supported.";
                foreach (var member in root.Members)
                {
                    if (member is BaseTypeDeclarationSyntax || member is DelegateDeclarationSyntax || member is MethodDeclarationSyntax
                        || (member is GlobalStatementSyntax global && global.Statement is LocalFunctionStatementSyntax))
                        continue;
                    var kind = member is GlobalStatementSyntax statement ? statement.Statement.Kind() : member.Kind();
                    return "SCRIPT_COMPILE_FAILED: " + source + " line " + Line(member)
                        + ": modules may only declare types, delegates and methods (found a top-level " + kind + ").";
                }
            }
            return null;
        }

        /// <summary>
        /// Q9 / 9.2: compiles saved modules (in dependency order) and the script as one submission.
        /// Each part starts with a #line directive, so diagnostics and runtime frames name
        /// module:&lt;name&gt; or script and the line inside that part. Leading using directives are hoisted
        /// above all parts and blanked in place, so lines and columns do not move.
        /// </summary>
        public static Dictionary<string, object> CompileModules(string code, string[] names, string[] codes,
            Type globalsType, Assembly[] assemblies, string[] imports, CancellationToken token)
        {
            var parts = new List<KeyValuePair<string, string>>();
            for (var i = 0; i < names.Length; i++) parts.Add(new KeyValuePair<string, string>("module:" + names[i], codes[i]));
            parts.Add(new KeyValuePair<string, string>("script", code));
            var lines = parts.ToDictionary(p => p.Key, p => ScriptExcerpt.SplitLines(p.Value), StringComparer.Ordinal);
            var result = CompileSource(BuildModuleSource(parts), lines, mapSources: true, globalsType, assemblies, imports, token);
            if (result["ok"] is bool ok && ok)
            {
                var signatures = new Dictionary<string, string[]>(StringComparer.Ordinal);
                for (var i = 0; i < names.Length; i++) signatures[names[i]] = Signatures(codes[i]);
                result["module_signatures"] = signatures;
            }
            return result;
        }

        internal static string BuildModuleSource(IList<KeyValuePair<string, string>> parts)
        {
            var head = new System.Text.StringBuilder();
            var body = new System.Text.StringBuilder();
            foreach (var part in parts)
            {
                var text = (part.Value ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
                var root = CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script)).GetCompilationUnitRoot();
                var chars = text.ToCharArray();
                foreach (var directive in root.Usings)
                {
                    head.Append("#line ").Append(Line(directive)).Append(" \"").Append(part.Key).Append("\"\n");
                    head.Append(directive.ToString().Replace('\n', ' ')).Append('\n');
                    for (var i = directive.Span.Start; i < directive.Span.End; i++)
                        if (chars[i] != '\n') chars[i] = ' ';
                }
                body.Append("#line 1 \"").Append(part.Key).Append("\"\n");
                body.Append(chars).Append('\n');
            }
            return head.ToString() + body.ToString();
        }

        private static string[] Signatures(string code)
        {
            var root = CSharpSyntaxTree.ParseText(code, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script)).GetCompilationUnitRoot();
            var signatures = new List<string>();
            foreach (var member in root.Members)
            {
                if (member is MethodDeclarationSyntax method)
                    signatures.Add(MethodSignature(method.ReturnType, method.Identifier.Text, method.TypeParameterList, method.ParameterList));
                else if (member is GlobalStatementSyntax global && global.Statement is LocalFunctionStatementSyntax local)
                    signatures.Add(MethodSignature(local.ReturnType, local.Identifier.Text, local.TypeParameterList, local.ParameterList));
                else if (member is DelegateDeclarationSyntax del)
                    signatures.Add("delegate " + MethodSignature(del.ReturnType, del.Identifier.Text, del.TypeParameterList, del.ParameterList));
                else if (member is BaseTypeDeclarationSyntax type)
                {
                    var keyword = type is TypeDeclarationSyntax typed ? typed.Keyword.Text : "enum";
                    signatures.Add(keyword + " " + type.Identifier.Text);
                    if (type is TypeDeclarationSyntax withMembers)
                        foreach (var inner in withMembers.Members.OfType<MethodDeclarationSyntax>()
                            .Where(m => m.Modifiers.Any(x => x.IsKind(SyntaxKind.PublicKeyword) || x.IsKind(SyntaxKind.InternalKeyword))))
                            signatures.Add(MethodSignature(inner.ReturnType, type.Identifier.Text + "." + inner.Identifier.Text, inner.TypeParameterList, inner.ParameterList));
                }
            }
            return signatures.Take(200).Select(s => s.Length > 512 ? s.Substring(0, 512) : s).ToArray();
        }

        private static string MethodSignature(TypeSyntax returnType, string name, TypeParameterListSyntax typeParameters, ParameterListSyntax parameters)
            => System.Text.RegularExpressions.Regex.Replace(returnType + " " + name + typeParameters + parameters, "\\s+", " ");

        private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        private static Dictionary<string, object> CompileSource(string code, Dictionary<string, string[]> partLines, bool mapSources,
            Type globalsType, Assembly[] assemblies, string[] imports, CancellationToken token)
        {
            var options = Options(globalsType, assemblies, imports, out var skipped).WithFilePath("script")
                .WithEmitDebugInformation(true).WithFileEncoding(System.Text.Encoding.UTF8);
            var script = CSharpScript.Create(code, options, globalsType);
            var compilation = script.GetCompilation();

            var peStream = new MemoryStream();
            var pdbStream = new MemoryStream();
            var emitOptions = new EmitOptions(
                debugInformationFormat:
#if NET
                DebugInformationFormat.PortablePdb
#else
                DebugInformationFormat.Pdb
#endif
            );

            var emitResult = compilation.Emit(peStream, pdbStream, options: emitOptions, cancellationToken: token);
#if !NET
            if (!emitResult.Success && emitResult.Diagnostics.Any(d => d.Id == "CS0041")
                && emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).All(d => d.Id == "CS0041"))
            {
                // Fallback cleanly on net48 environments without native DiaSymReader PDB writer.
                peStream = new MemoryStream();
                pdbStream = new MemoryStream();
                emitResult = compilation.Emit(peStream, cancellationToken: token);
            }
#endif

            var errors = emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            var diagnostics = errors.Take(20).Select(d =>
            {
                var span = d.Location.GetMappedLineSpan();
                var source = mapSources && partLines.ContainsKey(span.Path ?? string.Empty) ? span.Path : "script";
                var diagnostic = new Dictionary<string, object>
                {
                    ["source"] = source, ["line"] = span.StartLinePosition.Line + 1,
                    ["column"] = span.StartLinePosition.Character + 1, ["code"] = d.Id,
                    ["message"] = d.GetMessage(), ["severity"] = "error"
                };
                var excerpt = ScriptExcerpt.Build(partLines[source], span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
                if (excerpt != null) diagnostic["excerpt"] = excerpt;
                return diagnostic;
            }).ToArray();

            var ok = emitResult.Success && errors.Length == 0;
            var result = new Dictionary<string, object>
            {
                ["ok"] = ok,
                ["compiled"] = ok,
                ["error"] = ok ? null : "compile error: " + string.Join("\n", errors.Select(d => d.ToString())) + SkippedNote(skipped),
                ["diagnostics"] = diagnostics
            };
            if (skipped.Length != 0)
                result["skipped_references"] = skipped.Select(s => new Dictionary<string, object> { ["name"] = s.Name, ["reason"] = s.Reason }).ToArray();

            if (ok)
            {
                var entryPoint = compilation.GetEntryPoint(token);
                result["pe_bytes"] = peStream.ToArray();
                result["pdb_bytes"] = pdbStream.Length > 0 ? pdbStream.ToArray() : null;
                result["entry_type"] = entryPoint?.ContainingType?.MetadataName ?? "Submission#0";
                result["entry_method"] = entryPoint?.MetadataName ?? "<Factory>";
            }

            return result;
        }

        public static Dictionary<string, object> Execute(
            string code, object globals, Assembly[] assemblies, string[] imports, bool compileOnly, CancellationToken token)
        {
            var options = Options(globals.GetType(), assemblies, imports, out var skipped).WithFilePath("script")
                .WithEmitDebugInformation(true).WithFileEncoding(System.Text.Encoding.UTF8);
            var script = CSharpScript.Create(code, options, globals.GetType());
            var errors = script.Compile(token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            var sourceLines = ScriptExcerpt.SplitLines(code);
            var diagnostics = errors.Take(20).Select(d =>
            {
                var span = d.Location.GetMappedLineSpan();
                var diagnostic = new Dictionary<string, object>
                {
                    ["source"] = "script", ["line"] = span.StartLinePosition.Line + 1,
                    ["column"] = span.StartLinePosition.Character + 1, ["code"] = d.Id,
                    ["message"] = d.GetMessage(), ["severity"] = "error"
                };
                var excerpt = ScriptExcerpt.Build(sourceLines, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
                if (excerpt != null) diagnostic["excerpt"] = excerpt;
                return diagnostic;
            }).ToArray();
            var result = new Dictionary<string, object>
            {
                ["ok"] = errors.Length == 0, ["result"] = null,
                ["error"] = errors.Length == 0 ? null : "compile error: " + string.Join("\n", errors.Select(d => d.ToString())) + SkippedNote(skipped),
                ["compiled"] = errors.Length == 0, ["compile_only"] = compileOnly, ["executed"] = false,
                ["diagnostics"] = diagnostics, ["location"] = null
            };
            // rvt-mcp #38: a loaded DLL whose metadata Roslyn cannot read is left out of the compile and listed here.
            if (skipped.Length != 0)
                result["skipped_references"] = skipped.Select(s => new Dictionary<string, object> { ["name"] = s.Name, ["reason"] = s.Reason }).ToArray();
            if (errors.Length != 0 || compileOnly) return result;
            result["executed"] = true;
            try { result["result"] = script.RunAsync(globals, token).GetAwaiter().GetResult().ReturnValue; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var inner = ex.GetBaseException();
                result["ok"] = false;
                result["error"] = inner.GetType().Name + ": " + inner.Message;
                var frame = new System.Diagnostics.StackTrace(inner, true).GetFrames()?
                    .FirstOrDefault(f => f.GetFileLineNumber() > 0 && !string.IsNullOrEmpty(f.GetFileName()));
                if (frame != null)
                    result["location"] = new Dictionary<string, object>
                    {
                        ["source"] = "script", ["line"] = frame.GetFileLineNumber(),
                        ["column"] = frame.GetFileColumnNumber() > 0 ? (object)frame.GetFileColumnNumber() : null
                    };
            }
            return result;
        }

        private static string SkippedNote(SkippedScriptReference[] skipped) =>
            skipped.Length == 0 ? string.Empty
                : "\nSkipped references (unreadable metadata): " + string.Join(", ", skipped.Select(s => s.Name));

        private static ScriptOptions Options(Type globalsType, Assembly[] assemblies, string[] imports, out SkippedScriptReference[] skipped)
        {
            var compilerAssemblies = new[]
            {
                typeof(Compilation).Assembly, typeof(CSharpCompilation).Assembly,
                typeof(ScriptOptions).Assembly, typeof(CSharpScript).Assembly
            };
            var compilerNames = new HashSet<string>(compilerAssemblies.Select(a => a.GetName().Name), StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in assemblies)
            {
                if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) continue;
                var name = assembly.GetName().Name;
                if (!compilerNames.Contains(name) && !references.ContainsKey(name)) references.Add(name, assembly);
            }
            foreach (var assembly in compilerAssemblies) references[assembly.GetName().Name] = assembly;
            references[globalsType.Assembly.GetName().Name] = globalsType.Assembly;
            var metadata = ScriptReferences.FromPaths(references.Values.Select(a => a.Location), out skipped);
            return ScriptOptions.Default.WithSourceResolver(null)
                .WithReferences(metadata).WithImports(imports);
        }
    }
}
