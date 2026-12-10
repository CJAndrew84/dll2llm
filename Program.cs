using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DllToLLMDoc
{
    class XmlDocumentation
    {
        private readonly Dictionary<string, XElement> _members = new();

        public static XmlDocumentation Load(string xmlPath)
        {
            var doc = new XmlDocumentation();
            if (!File.Exists(xmlPath)) return doc;
            try
            {
                var xml = XDocument.Load(xmlPath);
                foreach (var member in xml.Descendants("member"))
                {
                    var name = member.Attribute("name")?.Value;
                    if (!string.IsNullOrEmpty(name))
                        doc._members[name] = member;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: Could not load XML from {xmlPath}: {ex.Message}");
            }
            return doc;
        }

        public void Merge(XmlDocumentation other)
        {
            foreach (var kv in other._members)
                _members.TryAdd(kv.Key, kv.Value);
        }

        // Resolves XML doc tags to readable text.
        // Handles <see cref>, <paramref>, <typeparamref>, <para>, <c>, <code>.
        static string GetXmlText(XElement element)
        {
            if (element == null) return null;
            var sb = new StringBuilder();
            foreach (var node in element.Nodes())
            {
                if (node is XText text)
                {
                    sb.Append(text.Value);
                }
                else if (node is XElement child)
                {
                    switch (child.Name.LocalName)
                    {
                        case "see":
                        case "seealso":
                            var cref = child.Attribute("cref")?.Value ?? child.Attribute("href")?.Value;
                            if (!string.IsNullOrEmpty(cref))
                            {
                                var memberPath = cref.Contains(':') ? cref.Substring(2) : cref;
                                var shortName = memberPath.Split('.').Last().Split('(').First();
                                sb.Append(shortName);
                            }
                            break;
                        case "paramref":
                        case "typeparamref":
                            sb.Append(child.Attribute("name")?.Value ?? "");
                            break;
                        case "c":
                        case "code":
                            sb.Append(child.Value);
                            break;
                        case "para":
                            sb.Append(GetXmlText(child));
                            sb.Append(' ');
                            break;
                        default:
                            sb.Append(GetXmlText(child));
                            break;
                    }
                }
            }
            var result = Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }

        string ResolveTag(string memberName, string tag)
        {
            if (!_members.TryGetValue(memberName, out var member)) return null;
            return GetXmlText(member.Element(tag));
        }

        public string GetSummary(string memberName) => ResolveTag(memberName, "summary");
        public string GetRemarks(string memberName) => ResolveTag(memberName, "remarks");
        public string GetValue(string memberName) => ResolveTag(memberName, "value");
        public string GetReturns(string memberName) => ResolveTag(memberName, "returns");

        public Dictionary<string, string> GetParameterDescriptions(string memberName)
        {
            var result = new Dictionary<string, string>();
            if (!_members.TryGetValue(memberName, out var member)) return result;
            foreach (var param in member.Elements("param"))
            {
                var name = param.Attribute("name")?.Value;
                var desc = GetXmlText(param);
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(desc))
                    result[name] = desc;
            }
            return result;
        }

        public Dictionary<string, string> GetTypeParamDescriptions(string memberName)
        {
            var result = new Dictionary<string, string>();
            if (!_members.TryGetValue(memberName, out var member)) return result;
            foreach (var tp in member.Elements("typeparam"))
            {
                var name = tp.Attribute("name")?.Value;
                var desc = GetXmlText(tp);
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(desc))
                    result[name] = desc;
            }
            return result;
        }

        public List<(string ExceptionType, string Description)> GetExceptions(string memberName)
        {
            var result = new List<(string, string)>();
            if (!_members.TryGetValue(memberName, out var member)) return result;
            foreach (var ex in member.Elements("exception"))
            {
                var cref = ex.Attribute("cref")?.Value ?? "";
                var exType = cref.Contains(':') ? cref.Substring(2).Split('.').Last() : cref;
                var desc = GetXmlText(ex) ?? "";
                result.Add((exType, desc));
            }
            return result;
        }
    }

    class Program
    {
        static XmlDocumentation _xmlDoc = new XmlDocumentation();
        static long _maximumOutputBytes = CatalogOutput.MaximumBytes;

        // Bound each topic page by both the type count and configured byte limit.
        const int MaxTypesPerFile = 50;

        static void SafeGeneratedWrite(string path, string content)
        {
            long bytes = Encoding.UTF8.GetByteCount(content) + Encoding.UTF8.GetPreamble().Length;
            if (bytes > _maximumOutputBytes)
                throw new InvalidDataException($"Output exceeds configured {_maximumOutputBytes}-byte limit: {path}");
            File.WriteAllText(path, content, Encoding.UTF8);
        }

        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "restore-shards")
            {
                if (args.Length != 3)
                {
                    Console.Error.WriteLine("Usage: dll2llm restore-shards <file.parts.json> <destination>");
                    Environment.ExitCode = 2;
                    return;
                }
                try { OutputSizeAudit.Restore(args[1], args[2]); }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
                return;
            }
            if (args.Length > 0 && args[0].Equals("catalog", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = ProductCatalog.Run(args);
                return;
            }

            if (args.Length > 0 && args[0] == "analyze")
            {
                string? Option(string key)
                {
                    var i = Array.IndexOf(args, key);
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
                }
                var source = Option("--source");
                var output = Option("--output");
                if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(output))
                {
                    Console.Error.WriteLine("Usage: dll2llm analyze --source <product-root> --output <output-dir> [--sdk <sdk-root>] [--catalog-output <separate-folder>]");
                    Environment.ExitCode = 2;
                    return;
                }
                try { ProductAnalyzer.Run(source, output, Option("--sdk"), Option("--catalog-output")); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "compose")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm compose <output-dir>");
                    Environment.ExitCode = 2;
                    return;
                }
                try
                {
                    var failures = AnalysisComposer.Compose(args[1]);
                    if (failures != 0)
                    {
                        Console.Error.WriteLine($"Composition completed with {failures} input errors; see composition-report.json.");
                        Environment.ExitCode = 1;
                    }
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "merge-headers")
            {
                if (args.Length < 5)
                {
                    Console.Error.WriteLine("Usage: dll2llm merge-headers <previous.json> <delta.json> <manifest.json> <output.json>");
                    Environment.ExitCode = 2;
                    return;
                }
                try { HeaderCatalogueMerge.Merge(args[1], args[2], args[3], args[4]); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "audit-recovery")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm audit-recovery <skills-dir> [--output audit.json] [--baseline prior-audit.json]");
                    Environment.ExitCode = 2;
                    return;
                }
                string? Option(string key)
                {
                    var i = Array.IndexOf(args, key);
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
                }
                try { RecoveryAudit.Write(args[1], Option("--output") ?? "dll2llm-recovery-audit.json", Option("--baseline")); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "manifest")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm manifest <directory> [--output manifest.json] [--previous old.json]");
                    Environment.ExitCode = 2;
                    return;
                }
                string? Option(string key)
                {
                    var i = Array.IndexOf(args, key);
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
                }
                try { IncrementalManifest.Write(args[1], Option("--output") ?? "dll2llm-manifest.json", Option("--previous")); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && (args[0] == "pdb" || args[0] == "demangle"))
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm pdb <directory> [--tool llvm-pdbutil] [--output file.json] OR demangle <exports.json> [--tool llvm-undname] [--output file.json]");
                    Environment.ExitCode = 2;
                    return;
                }
                string Option(string key, string fallback)
                {
                    var i = Array.IndexOf(args, key);
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
                }
                var pdb = args[0] == "pdb";
                var output = Option("--output", pdb ? "dll2llm-pdb.json" : "dll2llm-demangled.json");
                var tool = Option("--tool", pdb ? "llvm-pdbutil" : "llvm-undname");
                try
                {
                    if (pdb) NativeDebugSymbols.Inspect(args[1], output, tool, "llvm-undname");
                    else NativeDebugSymbols.Demangle(args[1], output, tool);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "index")
            {
                if (args.Length < 5)
                {
                    Console.Error.WriteLine("Usage: dll2llm index <managed.json> <headers.json> <exports.json> <output-dir>");
                    Environment.ExitCode = 2;
                    return;
                }
                try { UnifiedApiIndex.Build(args[1], args[2], args[3], args[4]); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }
            if (args.Length > 0 && args[0] == "search-index")
            {
                if (args.Length < 3)
                {
                    Console.Error.WriteLine("Usage: dll2llm search-index <api-index.json> <query> [--limit <number>]");
                    Environment.ExitCode = 2;
                    return;
                }
                var limitFlag = Array.IndexOf(args, "--limit");
                var limit = limitFlag >= 0 && limitFlag + 1 < args.Length && int.TryParse(args[limitFlag + 1], out var parsed)
                    ? parsed : 50;
                try { UnifiedApiIndex.Search(args[1], args[2], limit); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "correlate")
            {
                if (args.Length < 4)
                {
                    Console.Error.WriteLine("Usage: dll2llm correlate <managed.json> <headers.json> <exports.json> [--output <correlation.json>]");
                    Environment.ExitCode = 2;
                    return;
                }
                var index = Array.IndexOf(args, "--output");
                var output = index >= 0 && index + 1 < args.Length ? args[index + 1] : "dll2llm-correlation.json";
                try { ApiCorrelation.Write(args[1], args[2], args[3], output); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                return;
            }

            if (args.Length > 0 && args[0] == "self-test")
            {
                try { SmokeTests.Run(); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    Environment.ExitCode = 1;
                }
                return;
            }

            if (args.Length > 0 && (args[0] == "headers" || args[0] == "import-libs"))
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm headers|import-libs <sdk-directory> [--output <file.json>] [--tool <clang++|llvm-readobj>] [--include <directory>]...");
                    Environment.ExitCode = 2;
                    return;
                }
                string Option(string name, string fallback)
                {
                    var i = Array.IndexOf(args, name);
                    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
                }
                var includeDirs = new List<string>();
                for (int i = 2; i < args.Length - 1; i++)
                    if (args[i] == "--include") includeDirs.Add(args[++i]);
                var headers = args[0] == "headers";
                var tool = Option("--tool", headers ? "clang++" : "llvm-readobj");
                var destination = Option("--output", headers ? "dll2llm-headers.json" : "dll2llm-import-libs.json");
                try
                {
                    if (headers) CppSdkInventory.WriteHeaders(args[1], destination, tool, includeDirs.ToArray(), Option("--delta-manifest", "" ) is string delta && delta.Length > 0 ? delta : null);
                    else CppSdkInventory.WriteLibraries(args[1], destination, tool);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }

            if (args.Length > 0 && args[0] == "exports")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm exports <native.dll> [--output <exports.json>]");
                    Environment.ExitCode = 2;
                    return;
                }
                var outputFlag = Array.IndexOf(args, "--output");
                var exportPath = outputFlag >= 0 && outputFlag + 1 < args.Length
                    ? args[outputFlag + 1]
                    : Path.Combine(Environment.CurrentDirectory, "dll2llm-exports.json");
                try { NativeExports.WriteJson(args[1], exportPath); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }

            if (args.Length > 0 && args[0] == "metadata")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm metadata <managed.dll> [--output <metadata.json>]");
                    Environment.ExitCode = 2;
                    return;
                }
                var outputFlag = Array.IndexOf(args, "--output");
                var metadataPath = outputFlag >= 0 && outputFlag + 1 < args.Length
                    ? args[outputFlag + 1]
                    : Path.Combine(Environment.CurrentDirectory, "dll2llm-metadata.json");
                try { MetadataInventory.WriteJson(args[1], metadataPath); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }

            if (args.Length > 0 && args[0] == "scan")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: dll2llm scan <directory> [--output <inventory.json>]");
                    Environment.ExitCode = 2;
                    return;
                }
                var scanDirectory = args[1];
                var outputFlag = Array.IndexOf(args, "--output");
                var inventoryPath = outputFlag >= 0 && outputFlag + 1 < args.Length
                    ? args[outputFlag + 1]
                    : Path.Combine(Environment.CurrentDirectory, "dll2llm-inventory.json");
                try { BinaryInventory.WriteJson(scanDirectory, inventoryPath); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }

            var dllPaths = new List<string>();
            string installDir = null;
            string outputPath = null;
            string extraXmlPath = null;
            var referenceDirs = new List<string>();
            string resolutionReport = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--install":
                        if (i + 1 < args.Length) installDir = args[++i].Trim('"');
                        break;
                    case "--output":
                        if (i + 1 < args.Length) outputPath = args[++i].Trim('"');
                        break;
                    case "--reference-dir":
                        if (i + 1 < args.Length) referenceDirs.Add(args[++i].Trim('"'));
                        break;
                    case "--max-file-kib":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out var maxFileKiB) ||
                            maxFileKiB is < 16 or > 1024)
                        {
                            Console.Error.WriteLine("Error: --max-file-kib must be an integer from 16 through 1024.");
                            Environment.ExitCode = 2;
                            return;
                        }
                        _maximumOutputBytes = maxFileKiB * 1024L;
                        break;
                    case "--resolution-report":
                        if (i + 1 < args.Length) resolutionReport = args[++i].Trim('"');
                        break;
                    case "--xml":
                        if (i + 1 < args.Length) extraXmlPath = args[++i].Trim('"');
                        break;
                    default:
                        if (args[i].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            dllPaths.Add(args[i].Trim('"'));
                        break;
                }
            }

            if (dllPaths.Count == 0)
                RunInteractive(ref dllPaths, ref installDir, ref outputPath, ref extraXmlPath);

            if (dllPaths.Count == 0)
            {
                Console.WriteLine("Error: No DLL paths provided. Exiting.");
                return;
            }

            foreach (var dll in dllPaths)
            {
                if (!File.Exists(dll))
                {
                    Console.WriteLine($"Error: File not found: {dll}");
                    return;
                }
            }

            if (outputPath == null)
            {
                outputPath = Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(dllPaths[0])),
                    Path.GetFileNameWithoutExtension(dllPaths[0]).ToLower() + "-skill");
            }

            try
            {
                using var resolver = new AssemblyDependencyResolver(dllPaths, referenceDirs);
                LoadXmlDocs(dllPaths, extraXmlPath);
                try { GenerateSplitSkill(dllPaths, outputPath); }
                finally
                {
                    if (resolutionReport != null) resolver.WriteReport(resolutionReport);
                }
                if (installDir != null)
                    InstallSkill(outputPath, installDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                Environment.ExitCode = 1;
            }
        }

        static void RunInteractive(
            ref List<string> dllPaths,
            ref string installDir,
            ref string outputPath,
            ref string extraXmlPath)
        {
            Console.WriteLine("DLL to LLM Documentation Generator");
            Console.WriteLine("====================================");
            Console.WriteLine();
            Console.Write("DLL path(s) — comma-separated for multiple: ");
            var input = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(input))
            {
                foreach (var p in input.Split(','))
                {
                    var path = p.Trim().Trim('"');
                    if (!string.IsNullOrEmpty(path)) dllPaths.Add(path);
                }
            }

            if (dllPaths.Count == 0) return;

            Console.Write("Install to a skills directory when done? (y/N): ");
            var installAns = Console.ReadLine()?.Trim().ToLower();
            if (installAns == "y" || installAns == "yes")
            {
                Console.Write("Install directory: ");
                var dir = Console.ReadLine()?.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(dir)) installDir = dir;
            }

            string defaultOutput = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(dllPaths[0])),
                Path.GetFileNameWithoutExtension(dllPaths[0]).ToLower() + "-skill");

            Console.Write($"Output path [{defaultOutput}]: ");
            var userOut = Console.ReadLine()?.Trim().Trim('"');
            outputPath = string.IsNullOrWhiteSpace(userOut) ? defaultOutput : userOut;
        }

        // ── Assembly + XML loading ────────────────────────────────────────────

        static void RegisterAssemblyResolver(List<string> dllPaths)
        {
            var dllDirs = dllPaths
                .Select(p => Path.GetDirectoryName(Path.GetFullPath(p)))
                .Distinct()
                .ToList();

            // Tracks assembly names currently being resolved to prevent infinite re-entrancy.
            // Assembly.Load() inside the handler can re-fire AssemblyResolve for the same name
            // when the assembly is not found, causing a stack overflow without this guard.
            var resolving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            AppDomain.CurrentDomain.AssemblyResolve += (_, resolveArgs) =>
            {
                var assemblyName = resolveArgs.Name.Split(',')[0];

                if (!resolving.Add(assemblyName))
                    return null; // already in-progress for this name — break the cycle

                try
                {
                    foreach (var dir in dllDirs)
                    {
                        var candidate = Path.Combine(dir, assemblyName + ".dll");
                        if (File.Exists(candidate))
                        {
                            try { return Assembly.LoadFrom(candidate); } catch { }
                        }
                    }
                    try { return Assembly.Load(resolveArgs.Name); }
                    catch
                    {
                        Console.WriteLine($"Warning: Could not resolve dependency: {assemblyName}");
                        return null;
                    }
                }
                finally
                {
                    resolving.Remove(assemblyName);
                }
            };
        }

        static void LoadXmlDocs(List<string> dllPaths, string extraXmlPath)
        {
            foreach (var dll in dllPaths)
            {
                var xmlPath = Path.ChangeExtension(dll, ".xml");
                if (File.Exists(xmlPath))
                {
                    _xmlDoc.Merge(XmlDocumentation.Load(xmlPath));
                    Console.WriteLine($"Loaded XML: {Path.GetFileName(xmlPath)}");
                }
                else
                {
                    Console.WriteLine($"Warning: No XML documentation found for {Path.GetFileName(dll)} — descriptions will be empty.");
                }
            }

            if (!string.IsNullOrEmpty(extraXmlPath) && File.Exists(extraXmlPath))
            {
                _xmlDoc.Merge(XmlDocumentation.Load(extraXmlPath));
                Console.WriteLine($"Loaded extra XML: {Path.GetFileName(extraXmlPath)}");
            }
        }

        // ── Type loading ──────────────────────────────────────────────────────

        static List<Type> LoadTypes(IEnumerable<string> dllPaths)
        {
            var types = new List<Type>();
            foreach (var dllPath in dllPaths)
            {
                try
                {
                    var assembly = Assembly.LoadFrom(dllPath);
                    Console.WriteLine($"Loaded assembly: {assembly.GetName().Name} {assembly.GetName().Version}");
                    try
                    {
                        types.AddRange(assembly.GetTypes().Where(t => t.IsPublic));
                    }
                    catch (ReflectionTypeLoadException rtle)
                    {
                        var loaded = rtle.Types.Where(t => t != null && t.IsPublic).ToList();
                        types.AddRange(loaded);
                        Console.WriteLine($"Warning: {rtle.LoaderExceptions.Length} type(s) failed to load from {Path.GetFileName(dllPath)} — skipped.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error loading {Path.GetFileName(dllPath)}: {ex.Message}");
                }
            }
            return types.OrderBy(t => t.Namespace).ThenBy(t => t.Name).ToList();
        }

        // ── Skill generation ──────────────────────────────────────────────────

        static void GenerateSplitSkill(List<string> dllPaths, string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            var types = LoadTypes(dllPaths);
            var assemblyNames = dllPaths.Select(p => Path.GetFileNameWithoutExtension(p)).ToList();
            string skillName = assemblyNames[0].ToLower().Replace(' ', '-');

            var byNamespace = types
                .GroupBy(t => t.Namespace ?? "(Global)")
                .OrderBy(g => g.Key)
                .ToList();

            string commonPrefix = FindCommonPrefix(byNamespace.Select(g => g.Key));

            var buckets = new List<(string Label, string Filename, List<Type> Types, string Content)>();
            foreach (var nsGroup in byNamespace)
            {
                var ordered = nsGroup.OrderBy(t => t.Name).ToList();
                var baseFilename = NamespaceToFilename(nsGroup.Key, commonPrefix);
                var header = $"# {nsGroup.Key}\n\nNAMESPACE: {nsGroup.Key}\n{new string('-', 80)}\n\n";
                var headerBytes = Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetPreamble().Length;
                var pages = new List<(List<Type> Types, string Content)>();
                var pageTypes = new List<Type>();
                var pageContent = new StringBuilder();
                long pageBytes = headerBytes;

                void FinishPage()
                {
                    if (pageTypes.Count == 0) return;
                    pages.Add((pageTypes, pageContent.ToString()));
                    pageTypes = new List<Type>();
                    pageContent = new StringBuilder();
                    pageBytes = headerBytes;
                }

                foreach (var type in ordered)
                {
                    var typeContent = new StringBuilder();
                    try { DocumentType(type, typeContent); }
                    catch (Exception ex)
                    {
                        typeContent.AppendLine($"[ERROR DOCUMENTING TYPE] {type.Name}: {ex.Message}");
                        typeContent.AppendLine();
                    }

                    var typeText = typeContent.ToString();
                    var typeBytes = Encoding.UTF8.GetByteCount(typeText);
                    if (headerBytes + typeBytes > _maximumOutputBytes)
                        throw new InvalidDataException($"Documentation for {type.FullName} exceeds the configured file-size limit.");

                    if (pageTypes.Count > 0 &&
                        (pageTypes.Count >= MaxTypesPerFile || pageBytes + typeBytes > _maximumOutputBytes))
                        FinishPage();

                    pageTypes.Add(type);
                    pageContent.Append(typeText);
                    pageBytes += typeBytes;
                }
                FinishPage();

                for (var i = 0; i < pages.Count; i++)
                {
                    var filename = pages.Count == 1
                        ? baseFilename
                        : Path.GetFileNameWithoutExtension(baseFilename) + $"-part-{i + 1:D3}.md";
                    var label = pages.Count == 1 ? nsGroup.Key : $"{nsGroup.Key} [Part {i + 1}]";
                    buckets.Add((label, filename, pages[i].Types, header + pages[i].Content));
                }
            }

            Console.WriteLine();
            foreach (var bucket in buckets)
            {
                SafeGeneratedWrite(Path.Combine(outputDir, bucket.Filename), bucket.Content);
                Console.WriteLine($"  Written: {bucket.Filename} ({bucket.Types.Count} types)");
            }

            WriteIndexFile(outputDir, buckets);
            WriteSkillFile(outputDir, skillName, assemblyNames, buckets);

            Console.WriteLine();
            Console.WriteLine($"Skill generated: {outputDir}");
            Console.WriteLine($"  {buckets.Count} topic files, {types.Count} total public types");
            Console.WriteLine();
            Console.WriteLine("To install this Agent Skill, copy the folder to your tool's skills directory,");
            Console.WriteLine("or re-run this command with --install <path> to do it automatically.");
        }

        static void InstallSkill(string skillDir, string installDir)
        {
            var skillName = Path.GetFileName(skillDir.TrimEnd(Path.DirectorySeparatorChar));
            var dest = Path.Combine(installDir, skillName);

            Directory.CreateDirectory(installDir);

            foreach (var file in Directory.GetFiles(skillDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(skillDir, file);
                var target = Path.Combine(dest, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target, overwrite: true);
            }

            Console.WriteLine();
            Console.WriteLine($"Installed to: {dest}");
            Console.WriteLine("Restart your agent/tool to pick up the new skill.");
        }

        static void WriteIndexFile(
            string outputDir,
            List<(string Label, string Filename, List<Type> Types, string Content)> buckets)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# API Index");
            sb.AppendLine();
            sb.AppendLine("## Topic Files");
            sb.AppendLine();
            var topicPages = WriteIndexTablePages(
                outputDir,
                "INDEX-topics",
                "Topic Files",
                "| File | Namespace | Types |\n|------|-----------|-------|",
                buckets.Select(bucket => $"| [{bucket.Filename}]({bucket.Filename}) | {bucket.Label} | {bucket.Types.Count} |"));
            foreach (var page in topicPages)
                sb.AppendLine($"- [{page}]({page})");
            sb.AppendLine();
            sb.AppendLine("## Type Lookup");
            sb.AppendLine();
            var typePages = WriteIndexTablePages(
                outputDir,
                "INDEX-types",
                "Type Lookup",
                "| Type | Kind | File |\n|------|------|------|",
                buckets.SelectMany(bucket => bucket.Types.OrderBy(t => t.Name).Select(type =>
                {
                    var kind = type.IsInterface ? "Interface" :
                               type.IsEnum ? "Enum" :
                               type.IsValueType ? "Struct" :
                               type.IsAbstract ? "Abstract" : "Class";
                    return $"| {type.Name} | {kind} | [{bucket.Filename}]({bucket.Filename}) |";
                })));
            foreach (var page in typePages)
                sb.AppendLine($"- [{page}]({page})");
            SafeGeneratedWrite(Path.Combine(outputDir, "INDEX.md"), sb.ToString());
            Console.WriteLine($"  Written: INDEX.md ({buckets.Sum(bucket => bucket.Types.Count)} types indexed)");
        }

        static List<string> WriteIndexTablePages(
            string outputDir,
            string filenamePrefix,
            string title,
            string tableHeader,
            IEnumerable<string> rows)
        {
            var filenames = new List<string>();
            var pageRows = new List<string>();
            var pageNumber = 1;
            var pageHeader = $"# {title}\n\n{tableHeader}\n";
            var pageBytes = Encoding.UTF8.GetByteCount(pageHeader) + Encoding.UTF8.GetPreamble().Length;

            void FinishPage()
            {
                var filename = $"{filenamePrefix}-{pageNumber:D3}.md";
                var content = pageHeader + string.Join("\n", pageRows) + "\n";
                SafeGeneratedWrite(Path.Combine(outputDir, filename), content);
                filenames.Add(filename);
                pageNumber++;
                pageRows.Clear();
                pageBytes = Encoding.UTF8.GetByteCount(pageHeader) + Encoding.UTF8.GetPreamble().Length;
            }

            foreach (var row in rows)
            {
                var rowBytes = Encoding.UTF8.GetByteCount(row + "\n");
                if (pageRows.Count > 0 && pageBytes + rowBytes > _maximumOutputBytes)
                    FinishPage();
                if (pageBytes + rowBytes > _maximumOutputBytes)
                    throw new InvalidDataException($"An index row exceeds the configured file-size limit in {filenamePrefix}.");
                pageRows.Add(row);
                pageBytes += rowBytes;
            }

            if (pageRows.Count > 0 || filenames.Count == 0)
                FinishPage();
            return filenames;
        }

        static void WriteSkillFile(
            string outputDir,
            string skillName,
            List<string> assemblyNames,
            List<(string Label, string Filename, List<Type> Types, string Content)> buckets)
        {
            var displayName = string.Join(" + ", assemblyNames);
            var firstAssembly = assemblyNames[0];
            var sb = new StringBuilder();

            sb.AppendLine("---");
            sb.AppendLine($"name: {skillName}");
            sb.AppendLine($"description: >-");
            sb.AppendLine($"  {displayName} API reference for writing plugins, add-ins, and automation code.");
            sb.AppendLine($"  Provides classes, methods, properties, events, and enums.");
            sb.AppendLine($"  Use when writing {firstAssembly} code, implementing {firstAssembly} workflows,");
            sb.AppendLine($"  or asking about {displayName} API types, methods, or namespaces.");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine($"# {displayName} API");
            sb.AppendLine();
            sb.AppendLine("## How to use this skill");
            sb.AppendLine();
            sb.AppendLine("1. Read [INDEX.md](INDEX.md) to find the type or namespace you need.");
            sb.AppendLine("2. Open the relevant topic file listed in the index.");
            sb.AppendLine("3. Each topic file covers one namespace group with full type documentation.");
            sb.AppendLine();
            sb.AppendLine("## Topic files");
            sb.AppendLine();
            foreach (var bucket in buckets)
                sb.AppendLine($"- [{bucket.Filename}]({bucket.Filename}) — {bucket.Label} ({bucket.Types.Count} types)");

            SafeGeneratedWrite(Path.Combine(outputDir, "SKILL.md"), sb.ToString());
            Console.WriteLine($"  Written: SKILL.md");
        }

        // ── Namespace helpers ─────────────────────────────────────────────────

        static string FindCommonPrefix(IEnumerable<string> namespaces)
        {
            var valid = namespaces.Where(ns => ns != "(Global)").ToList();
            if (!valid.Any()) return "";
            var parts = valid.Select(ns => ns.Split('.')).ToList();
            var result = new List<string>();
            int minLen = parts.Min(p => p.Length);
            for (int i = 0; i < minLen - 1; i++)
            {
                var part = parts[0][i];
                if (parts.All(p => p[i] == part)) result.Add(part);
                else break;
            }
            return string.Join(".", result);
        }

        static string NamespaceToFilename(string ns, string commonPrefix)
        {
            var suffix = !string.IsNullOrEmpty(commonPrefix) && ns.StartsWith(commonPrefix + ".")
                ? ns.Substring(commonPrefix.Length + 1)
                : ns;
            if (string.IsNullOrEmpty(suffix)) suffix = ns;
            var safe = Regex.Replace(suffix.ToLower(), @"[^a-z0-9\-]", "-");
            return safe.Trim('-') + ".md";
        }

        // ── XML member name helpers ───────────────────────────────────────────

        // Builds the XML doc member name key (e.g. "M:Namespace.Class.Method(param)")
        // following the standard documented at:
        // https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/xmldoc/
        static string GetXmlMemberName(MemberInfo member)
        {
            if (member is Type t)
            {
                // Always use the generic type definition FullName to match XML keys
                var fullName = t.IsGenericType ? t.GetGenericTypeDefinition().FullName : t.FullName;
                return $"T:{fullName}";
            }

            var declType = member.DeclaringType;
            var declTypeName = declType.IsGenericType
                ? declType.GetGenericTypeDefinition().FullName
                : declType.FullName;

            if (member is MethodBase method)
            {
                var methodName = method is ConstructorInfo ? "#ctor" : method.Name;
                string genericArity = method is MethodInfo mi && mi.IsGenericMethodDefinition
                    ? $"``{mi.GetGenericArguments().Length}"
                    : "";
                var parameters = method.GetParameters()
                    .Select(p => GetXmlTypeName(p.ParameterType, method))
                    .ToList();
                var key = $"M:{declTypeName}.{methodName}{genericArity}";
                if (parameters.Any()) key += $"({string.Join(",", parameters)})";
                return key;
            }

            char prefix = member.MemberType switch
            {
                MemberTypes.Property => 'P',
                MemberTypes.Field => 'F',
                MemberTypes.Event => 'E',
                _ => 'M'
            };
            return $"{prefix}:{declTypeName}.{member.Name}";
        }

        // Converts a parameter Type to its XML doc string representation.
        // Generic type arguments use {curly} braces; generic parameters use `N / ``N notation.
        static string GetXmlTypeName(Type type, MethodBase context = null)
        {
            if (type.IsByRef)
                return GetXmlTypeName(type.GetElementType(), context) + "@";
            if (type.IsArray)
                return GetXmlTypeName(type.GetElementType(), context) + "[]";

            if (type.IsGenericParameter)
            {
                if (context is MethodInfo mi && mi.IsGenericMethodDefinition)
                {
                    int idx = Array.IndexOf(mi.GetGenericArguments(), type);
                    if (idx >= 0) return $"``{idx}";
                }
                return $"`{type.GenericParameterPosition}";
            }

            if (type.IsGenericType)
            {
                var baseName = (type.GetGenericTypeDefinition().FullName ?? type.Name).Split('`')[0];
                var args = type.GetGenericArguments().Select(a => GetXmlTypeName(a, context));
                return $"{baseName}{{{string.Join(",", args)}}}";
            }

            return type.FullName ?? type.Name;
        }

        // ── Type documentation ────────────────────────────────────────────────

        static void DocumentType(Type type, StringBuilder sb)
        {
            string typeKind = type.IsInterface ? "INTERFACE" :
                              type.IsEnum ? "ENUM" :
                              type.IsValueType ? "STRUCT" :
                              type.IsAbstract ? "ABSTRACT CLASS" : "CLASS";

            sb.AppendLine($"[{typeKind}] {type.Name}");
            sb.AppendLine($"Full Name: {type.FullName}");

            var typeXmlName = GetXmlMemberName(type);
            var summary = _xmlDoc.GetSummary(typeXmlName);
            var remarks = _xmlDoc.GetRemarks(typeXmlName);
            if (!string.IsNullOrEmpty(summary)) sb.AppendLine($"Description: {summary}");
            if (!string.IsNullOrEmpty(remarks)) sb.AppendLine($"Remarks: {remarks}");

            if (type.BaseType != null && type.BaseType != typeof(object) && type.BaseType != typeof(ValueType))
                sb.AppendLine($"Inherits: {type.BaseType.Name}");

            // Only show interfaces declared directly on this type (not inherited ones)
            var baseInterfaces = type.BaseType?.GetInterfaces() ?? Array.Empty<Type>();
            var directInterfaces = type.GetInterfaces()
                .Where(i => i.IsPublic && !baseInterfaces.Contains(i))
                .ToList();
            if (directInterfaces.Any())
                sb.AppendLine($"Implements: {string.Join(", ", directInterfaces.Select(i => GetFriendlyTypeName(i)))}");

            if (type.IsGenericTypeDefinition)
            {
                var typeParams = type.GetGenericArguments();
                var typeParamDescs = _xmlDoc.GetTypeParamDescriptions(typeXmlName);
                var paramStrs = typeParams.Select(tp =>
                {
                    typeParamDescs.TryGetValue(tp.Name, out var desc);
                    return string.IsNullOrEmpty(desc) ? tp.Name : $"{tp.Name}: {desc}";
                });
                sb.AppendLine($"Type Parameters: <{string.Join(", ", paramStrs)}>");
            }

            sb.AppendLine();

            if (type.IsEnum)
            {
                sb.AppendLine("  Values:");
                foreach (var value in Enum.GetValues(type))
                {
                    try { sb.AppendLine($"    - {value} = {Convert.ToInt64(value)}"); }
                    catch { sb.AppendLine($"    - {value}"); }
                }
                sb.AppendLine();
                sb.AppendLine(new string('-', 80));
                sb.AppendLine();
                return;
            }

            // Constructors
            var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).ToList();
            if (constructors.Any())
            {
                sb.AppendLine("  CONSTRUCTORS:");
                foreach (var ctor in constructors)
                {
                    try
                    {
                        sb.AppendLine($"    new {type.Name}({GetParameterList(ctor.GetParameters())})");
                        AppendMemberDocs(sb, GetXmlMemberName(ctor), ctor.GetParameters(), false);
                    }
                    catch (Exception ex)
                    {
                        sb.AppendLine($"    [SKIPPED CONSTRUCTOR]: {ex.Message}");
                    }
                }
                sb.AppendLine();
            }

            // Properties declared on this type only
            var properties = type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(p => p.DeclaringType == type)
                .OrderBy(p => p.Name)
                .ToList();
            if (properties.Any())
            {
                sb.AppendLine("  PROPERTIES:");
                foreach (var prop in properties)
                {
                    try
                    {
                        var access = prop.CanRead && prop.CanWrite ? "get; set;" :
                                     prop.CanRead ? "get;" : "set;";
                        var staticMod = prop.GetMethod?.IsStatic == true ? "static " : "";
                        sb.AppendLine($"    {staticMod}{GetFriendlyTypeName(prop.PropertyType)} {prop.Name} {{ {access} }}");
                        var propXml = GetXmlMemberName(prop);
                        var propDesc = _xmlDoc.GetSummary(propXml) ?? _xmlDoc.GetValue(propXml);
                        if (!string.IsNullOrEmpty(propDesc)) sb.AppendLine($"      Description: {propDesc}");
                    }
                    catch (Exception ex)
                    {
                        var recovered = ReflectionSignatureRecovery.Property(prop);
                        sb.AppendLine(recovered is null
                            ? $"    [SKIPPED PROPERTY] {prop.Name}: {ex.Message}"
                            : $"    {recovered} [RECOVERED: CLR metadata]");
                    }
                }
                sb.AppendLine();
            }

            // Methods declared on this type only
            var methods = type
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => !m.IsSpecialName && m.DeclaringType == type)
                .OrderBy(m => m.Name)
                .ToList();
            if (methods.Any())
            {
                sb.AppendLine("  METHODS:");
                foreach (var method in methods)
                {
                    try
                    {
                        var staticMod = method.IsStatic ? "static " : "";
                        var returnType = GetFriendlyTypeName(method.ReturnType);
                        var genericParams = method.IsGenericMethodDefinition
                            ? $"<{string.Join(", ", method.GetGenericArguments().Select(g => g.Name))}>"
                            : "";
                        sb.AppendLine($"    {staticMod}{returnType} {method.Name}{genericParams}({GetParameterList(method.GetParameters())})");
                        AppendMemberDocs(sb, GetXmlMemberName(method), method.GetParameters(), method.ReturnType != typeof(void));
                    }
                    catch (Exception ex)
                    {
                        var recovered = ReflectionSignatureRecovery.Method(method);
                        sb.AppendLine(recovered is null
                            ? $"    [SKIPPED METHOD] {method.Name}: {ex.Message}"
                            : $"    {recovered} [RECOVERED: CLR metadata]");
                    }
                }
                sb.AppendLine();
            }

            // Events declared on this type only
            var events = type
                .GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(e => e.DeclaringType == type)
                .ToList();
            if (events.Any())
            {
                sb.AppendLine("  EVENTS:");
                foreach (var evt in events)
                {
                    sb.AppendLine($"    event {GetFriendlyTypeName(evt.EventHandlerType)} {evt.Name}");
                    var evtDesc = _xmlDoc.GetSummary(GetXmlMemberName(evt));
                    if (!string.IsNullOrEmpty(evtDesc)) sb.AppendLine($"      Description: {evtDesc}");
                }
                sb.AppendLine();
            }

            // Constants and static fields
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral || f.IsStatic)
                .ToList();
            if (fields.Any())
            {
                sb.AppendLine("  CONSTANTS/STATIC FIELDS:");
                foreach (var field in fields)
                {
                    var value = "";
                    if (field.IsLiteral)
                    {
                        try { value = $" = {field.GetRawConstantValue()}"; } catch { }
                    }
                    sb.AppendLine($"    const {GetFriendlyTypeName(field.FieldType)} {field.Name}{value}");
                    var fieldDesc = _xmlDoc.GetSummary(GetXmlMemberName(field));
                    if (!string.IsNullOrEmpty(fieldDesc)) sb.AppendLine($"      Description: {fieldDesc}");
                }
                sb.AppendLine();
            }

            sb.AppendLine(new string('-', 80));
            sb.AppendLine();
        }

        static void AppendMemberDocs(StringBuilder sb, string xmlKey, ParameterInfo[] parameters, bool showReturns)
        {
            var summary = _xmlDoc.GetSummary(xmlKey);
            if (!string.IsNullOrEmpty(summary)) sb.AppendLine($"      Description: {summary}");

            var paramDescs = _xmlDoc.GetParameterDescriptions(xmlKey);
            foreach (var param in parameters)
            {
                if (paramDescs.TryGetValue(param.Name, out var desc))
                    sb.AppendLine($"      @{param.Name}: {desc}");
            }

            if (showReturns)
            {
                var returns = _xmlDoc.GetReturns(xmlKey);
                if (!string.IsNullOrEmpty(returns)) sb.AppendLine($"      Returns: {returns}");
            }

            foreach (var (exType, exDesc) in _xmlDoc.GetExceptions(xmlKey))
            {
                sb.AppendLine(string.IsNullOrEmpty(exDesc)
                    ? $"      Throws {exType}"
                    : $"      Throws {exType}: {exDesc}");
            }
        }

        // ── Type name helpers ─────────────────────────────────────────────────

        static string GetParameterList(ParameterInfo[] parameters)
        {
            if (parameters.Length == 0) return "";
            return string.Join(", ", parameters.Select(p =>
            {
                var modifier = p.IsOut ? "out " :
                               p.ParameterType.IsByRef ? "ref " :
                               p.GetCustomAttributes(typeof(ParamArrayAttribute), false).Any() ? "params " : "";
                var defaultValue = p.HasDefaultValue && p.DefaultValue != null
                    ? $" = {p.DefaultValue}" : "";
                return $"{modifier}{GetFriendlyTypeName(p.ParameterType)} {p.Name}{defaultValue}";
            }));
        }

        static string GetFriendlyTypeName(Type type)
        {
            if (type == null) return "void";
            if (type == typeof(void)) return "void";
            if (type == typeof(int)) return "int";
            if (type == typeof(string)) return "string";
            if (type == typeof(bool)) return "bool";
            if (type == typeof(double)) return "double";
            if (type == typeof(float)) return "float";
            if (type == typeof(decimal)) return "decimal";
            if (type == typeof(long)) return "long";
            if (type == typeof(uint)) return "uint";
            if (type == typeof(ulong)) return "ulong";
            if (type == typeof(byte)) return "byte";
            if (type == typeof(short)) return "short";
            if (type == typeof(char)) return "char";
            if (type == typeof(object)) return "object";
            if (type == typeof(IntPtr)) return "IntPtr";
            if (type.IsByRef) return GetFriendlyTypeName(type.GetElementType());
            if (type.IsArray) return GetFriendlyTypeName(type.GetElementType()) + "[]";
            if (type.IsGenericType)
            {
                var baseName = type.GetGenericTypeDefinition().Name.Split('`')[0];
                var args = type.GetGenericArguments().Select(GetFriendlyTypeName);
                return $"{baseName}<{string.Join(", ", args)}>";
            }
            return type.Name;
        }
    }
}
