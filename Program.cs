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

        const int MaxTypesPerFile = 50;
        const int DefaultMaxFileBytes = 256 * 1024;
        const int MinFileBytes = 16 * 1024;
        const int MaxFileBytes = 1024 * 1024;
        static int _maxFileBytes = DefaultMaxFileBytes;
        static readonly Encoding OutputEncoding = new UTF8Encoding(false);
        const string GitAttributes = "*.md text diff merge=text -filter\n";

        static void Main(string[] args)
        {
            var dllPaths = new List<string>();
            string installDir = null;
            string outputPath = null;
            string extraXmlPath = null;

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
                    case "--max-file-kib":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], out var kib)
                            || kib < MinFileBytes / 1024 || kib > MaxFileBytes / 1024)
                        {
                            Console.Error.WriteLine("--max-file-kib must be an integer from 16 to 1024.");
                            Environment.ExitCode = 1;
                            return;
                        }
                        _maxFileBytes = kib * 1024;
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
                RegisterAssemblyResolver(dllPaths);
                LoadXmlDocs(dllPaths, extraXmlPath);

                GenerateSplitSkill(dllPaths, outputPath);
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

        // Byte counts are for the actual BOM-free UTF-8 files, not UTF-16 characters.
        static int Bytes(string value) => OutputEncoding.GetByteCount(value);

        static void WriteChecked(string directory, string filename, string content)
        {
            if (Bytes(content) > _maxFileBytes)
                throw new InvalidOperationException($"Generated file exceeds byte limit: {filename}");
            File.WriteAllText(Path.Combine(directory, filename), content, OutputEncoding);
        }

        // Prefer complete lines; a single oversized XML documentation line is split
        // on Unicode scalar boundaries. Concatenating the parts restores the original.
        static IEnumerable<string> SplitUtf8(string text, int budget)
        {
            if (budget < 4) throw new InvalidOperationException("Insufficient page capacity.");
            int offset = 0;
            while (offset < text.Length)
            {
                int pos = offset, bytes = 0, lastNewline = -1;
                while (pos < text.Length)
                {
                    if (!Rune.TryGetRuneAt(text, pos, out var rune))
                        throw new InvalidOperationException("Invalid UTF-16 in generated documentation.");
                    if (bytes + rune.Utf8SequenceLength > budget) break;
                    bytes += rune.Utf8SequenceLength;
                    pos += rune.Utf16SequenceLength;
                    if (rune.Value == '\n') lastNewline = pos;
                }
                if (pos < text.Length && lastNewline > offset) pos = lastNewline;
                yield return text.Substring(offset, pos - offset);
                offset = pos;
            }
        }

        static void GenerateSplitSkill(List<string> dllPaths, string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            var types = LoadTypes(dllPaths);
            var assemblyNames = dllPaths.Select(p => Path.GetFileNameWithoutExtension(p)).ToList();
            string skillName = assemblyNames[0].ToLowerInvariant().Replace(' ', '-');
            var byNamespace = types.GroupBy(t => t.Namespace ?? "(Global)")
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            string commonPrefix = FindCommonPrefix(byNamespace.Select(g => g.Key));
            var pages = new List<(string Label, string Filename, List<Type> Types)>();
            int sequence = 0;
            foreach (var nsGroup in byNamespace)
            {
                string slug = Path.GetFileNameWithoutExtension(NamespaceToFilename(nsGroup.Key, commonPrefix));
                if (slug.Length > 70) slug = slug.Substring(0, 70);
                string header = $"# {nsGroup.Key}\n\nNAMESPACE: {nsGroup.Key}\n\n";
                const string continuationMarker = "<!-- dll2llm-continuation -->\n";
                int capacity = _maxFileBytes - Bytes(header) - Bytes(continuationMarker);
                if (capacity < 4) throw new InvalidOperationException("Namespace heading exceeds page capacity.");
                var body = new StringBuilder();
                var pageTypes = new List<Type>();
                int bodyBytes = 0;
                void Flush(bool continuation = false)
                {
                    if (pageTypes.Count == 0) return;
                    string filename = $"topic-{++sequence:D6}-{slug}.md";
                    WriteChecked(outputDir, filename, header + (continuation ? continuationMarker : "") + body.ToString());
                    pages.Add((nsGroup.Key, filename, new List<Type>(pageTypes)));
                    body.Clear();
                    pageTypes.Clear();
                    bodyBytes = 0;
                }

                foreach (var type in nsGroup.OrderBy(t => t.Name, StringComparer.Ordinal)
                    .ThenBy(t => t.Assembly.FullName, StringComparer.Ordinal))
                {
                    var block = new StringBuilder();
                    try { DocumentType(type, block); }
                    catch (Exception ex)
                    {
                        block.AppendLine($"[ERROR DOCUMENTING TYPE] {type.Name}: {ex.Message}");
                    }
                    string documentation = block.ToString().Replace("\r\n", "\n");
                    int size = Bytes(documentation);
                    if (size > capacity)
                    {
                        Flush();
                        // A large type may have several pages, each indexed under the same type.
                        bool continuation = false;
                        foreach (var part in SplitUtf8(documentation, capacity))
                        {
                            body.Append(part);
                            pageTypes.Add(type);
                            Flush(continuation);
                            continuation = true;
                        }
                        continue;
                    }
                    if (pageTypes.Count >= MaxTypesPerFile || bodyBytes + size > capacity) Flush();
                    body.Append(documentation);
                    bodyBytes += size;
                    pageTypes.Add(type);
                }
                Flush();
            }

            WriteIndexFile(outputDir, pages);
            WriteSkillFile(outputDir, skillName, assemblyNames);
            string attributes = Path.Combine(outputDir, ".gitattributes");
            if (!File.Exists(attributes))
                WriteChecked(outputDir, ".gitattributes", GitAttributes);
            else if (File.ReadAllText(attributes) != GitAttributes)
                Console.WriteLine("Warning: Existing .gitattributes retained; verify generated Markdown is not LFS-filtered.");

            // Existing files are not deleted: use a fresh output directory when regenerating.
            // Do not report success if leftover Markdown violates the advertised bound.
            foreach (var file in Directory.EnumerateFiles(outputDir, "*.md", SearchOption.AllDirectories))
            {
                if (new FileInfo(file).Length > _maxFileBytes)
                    throw new InvalidOperationException($"Oversized existing file: {file}. Regenerate into a fresh directory.");
            }
            Console.WriteLine($"Skill generated: {outputDir}");
            Console.WriteLine($"  {pages.Count} topic files, {types.Count} total public types; maximum {_maxFileBytes} UTF-8 bytes per generated file.");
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
            List<(string Label, string Filename, List<Type> Types)> pages)
        {
            const string header = "# API Index\n\nEach row links to a topic page. Repeated types continue on additional pages.\n\n| Type (fully qualified) | Kind | Topic |\n|---|---|---|\n";
            // Reserve space for page navigation, including when the index itself grows large.
            int capacity = _maxFileBytes - Bytes(header) - 512;
            var indexPages = new List<string>();
            var body = new StringBuilder();
            int bodyBytes = 0;
            foreach (var (_, filename, pageTypes) in pages)
            {
                foreach (var type in pageTypes)
                {
                    var kind = type.IsInterface ? "Interface" : type.IsEnum ? "Enum" :
                        type.IsValueType ? "Struct" : type.IsAbstract ? "Abstract" : "Class";
                    var name = (type.FullName ?? type.Name).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
                    string row = $"| {name} | {kind} | [{filename}]({filename}) |\n";
                    int size = Bytes(row);
                    if (size > capacity)
                    {
                        // Preserve the exact name in the topic; keep the index row navigable.
                        row = $"| (Long type name; see topic) | {kind} | [{filename}]({filename}) |\n";
                        size = Bytes(row);
                    }
                    if (bodyBytes + size > capacity)
                    {
                        indexPages.Add(body.ToString());
                        body.Clear();
                        bodyBytes = 0;
                    }
                    body.Append(row);
                    bodyBytes += size;
                }
            }
            indexPages.Add(body.ToString());
            string IndexName(int i) => i == 0 ? "INDEX.md" : $"INDEX-{i + 1:D6}.md";
            for (int i = 0; i < indexPages.Count; i++)
            {
                var navigation = new StringBuilder($"\nPage {i + 1} of {indexPages.Count}. ");
                if (i > 0) navigation.Append($"[Previous]({IndexName(i - 1)}) ");
                if (i + 1 < indexPages.Count) navigation.Append($"[Next]({IndexName(i + 1)}) ");
                navigation.Append("\n");
                WriteChecked(outputDir, IndexName(i), header + indexPages[i] + navigation.ToString());
            }
            Console.WriteLine($"  Written: {indexPages.Count} index page(s)");
        }

        static void WriteSkillFile(string outputDir, string skillName, List<string> assemblyNames)
        {
            var firstAssembly = assemblyNames[0];
            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"name: {skillName}");
            sb.AppendLine("description: >-");
            sb.AppendLine($"  {firstAssembly} API reference for writing plugins, add-ins and automation.");
            sb.AppendLine("  Provides classes, methods, properties, events, and enums.");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine($"# {firstAssembly} API");
            sb.AppendLine();
            sb.AppendLine("## How to use this skill");
            sb.AppendLine();
            sb.AppendLine("1. Read [INDEX.md](INDEX.md) to find the type or namespace you need.");
            sb.AppendLine("2. Follow Next links for additional index pages.");
            sb.AppendLine("3. Open every topic link for the requested type; repeated entries are continuations.");
            sb.AppendLine("4. Topic pages contain extracted metadata, not proof of runtime support.");
            sb.AppendLine();
            sb.AppendLine($"Assemblies processed: {assemblyNames.Count}.");
            WriteChecked(outputDir, "SKILL.md", sb.ToString().Replace("\r\n", "\n"));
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
                        sb.AppendLine($"    [SKIPPED PROPERTY] {prop.Name}: {ex.Message}");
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
                        sb.AppendLine($"    [SKIPPED METHOD] {method.Name}: {ex.Message}");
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
