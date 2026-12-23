using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class GlossaryTests
    {
        static readonly string[] ShaderExtensions = { ".hlsl", ".shader", ".compute", ".shadersubgraph" };

        [Test]
        public void Glossary_NamesOnlyWhatTheSourceDeclares()
        {
            // Every term of the real GLOSSARY.md has one row, and every name in its third column is in the package's source.
            string root = FindRepoRoot();
            string pluginsFolder = Path.Combine(root, "Assets", "Editor", "Plugins") + Path.DirectorySeparatorChar;
            List<string> sources = new List<string>();
            List<string> shaderFiles = new List<string>();

            foreach (string folder in new[] { "Runtime", "Editor" })
            {
                foreach (string path in Directory.GetFiles(Path.Combine(root, "Assets", folder), "*", SearchOption.AllDirectories))
                {
                    if (path.StartsWith(pluginsFolder, StringComparison.Ordinal))
                        continue;

                    if (Path.GetExtension(path) == ".cs")
                        sources.Add(File.ReadAllText(path));
                    else if (ShaderExtensions.Contains(Path.GetExtension(path)))
                        shaderFiles.Add(Path.GetFileName(path));
                }
            }

            List<string> problems = FindProblems(File.ReadAllText(Path.Combine(root, "GLOSSARY.md")), sources, shaderFiles);

            Assert.IsEmpty(problems, string.Join("\n", problems));
        }

        [TestCase("FrameVideoBlockMap")]
        [TestCase("FrameVideoBlockMap.FindStoredBlocks")]
        [TestCase("FrameVideoBlockMap.BlockPixels")]
        [TestCase("FrameVideoBlockMap.IntsPerRun")]
        [TestCase("FrameVideoBlockMap.GetRuns")]
        [TestCase("FrameVideoBlockMap.RunKind")]
        [TestCase("FrameVideoBlockMap.RunKind.Stored")]
        [TestCase("RunKind.Stored")]
        [TestCase("FrameVideoFramePacker")]
        [TestCase("FrameVideoSampleMotion.hlsl")]
        public void FindProblems_NameInTheSource_Passes(string name)
        {
            // Two files declare the partial FrameVideoBlockMap: a method and a nested enum in one, two constants and a method in the other.
            // The '{' in the second file is a char, so it opens no block.
            const string FirstFile = @"
namespace Brian.FrameVideo
{
    public delegate int FrameVideoFramePacker(byte[] source, int sourceLength);

    public static partial class FrameVideoBlockMap
    {
        public static void FindStoredBlocks(byte[] pixels, bool[] stored) { }

        enum RunKind
        {
            Empty,
            Stored
        }
    }
}";
            const string SecondFile = @"
public static partial class FrameVideoBlockMap
{
    [Range(0, 8)]
    public const int BlockPixels = 4, IntsPerRun = 3;

    public static Dictionary<string, List<int>> GetRuns<T>(T map) => Split(map, '{');
}";
            string glossary = Glossary($"| stored block | A block with something to show. | `{name}` |");

            List<string> problems = FindProblems(glossary, new[] { FirstFile, SecondFile }, new[] { "FrameVideoSampleMotion.hlsl" });

            CollectionAssert.IsEmpty(problems);
        }

        [TestCase("FrameVideoBlockMap.FindKeptBlocks")]
        [TestCase("FrameVideoKeptMap")]
        [TestCase("FrameVideoKeptMap.FindStoredBlocks")]
        [TestCase("FindStoredBlocks")]
        [TestCase("FrameVideoKeptBlocks.hlsl")]
        public void FindProblems_NameNotInTheSource_Fails(string name)
        {
            // The row also names FindStoredBlocks, which exists, so only the other name is a problem.
            string glossary = Glossary($"| stored block | A block with something to show. | `FrameVideoBlockMap.FindStoredBlocks`, `{name}` |");

            List<string> problems = FindProblems(glossary, new[] { BlockMapWith("") }, new[] { "FrameVideoSampleMotion.hlsl" });

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("\"stored block\"", problems[0]);
            StringAssert.Contains($"{name},", problems[0]);
        }

        [TestCase("// static void FindKeptBlocks() { }")]
        [TestCase("/* static void FindKeptBlocks() { } */")]
        [TestCase("const string Names = \"Write, FindKeptBlocks, Read\";")]
        [TestCase("const string Names = @\"C:\\, FindKeptBlocks, D:\\\";")]
        [TestCase("static string names = $\"{Join(\", FindKeptBlocks, \")}\";")]
        public void FindProblems_NameOnlyInACommentOrAString_Fails(string line)
        {
            // Each line would declare FindKeptBlocks if its comment or string were code.
            string glossary = Glossary("| stored block | A block with something to show. | `FrameVideoBlockMap.FindKeptBlocks` |");

            List<string> problems = FindProblems(glossary, new[] { BlockMapWith(line) }, new string[0]);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("FrameVideoBlockMap.FindKeptBlocks", problems[0]);
        }

        [TestCase("keptBlocks", "static void Write() { int keptBlocks = 0; }")]
        [TestCase("keptBlocks", "static void Write(int keptBlocks, int size) { }")]
        [TestCase("keptBlocks", "static int size = (1 + 2) * keptBlocks;")]
        [TestCase("keptBlocks", "static int size => keptBlocks;")]
        [TestCase("keptBlocks", "class Writer { int keptBlocks; }")]
        [TestCase("KeptBlocks", "class Writer : KeptBlocks { }")]
        [TestCase("KeptBlocks", "[KeptBlocks(4)] static int size;")]
        public void FindProblems_NameTheTypeUsesButDoesntDeclare_Fails(string name, string line)
        {
            // The name is a local, a parameter, part of a value, a nested type's member or base type, or an attribute.
            string glossary = Glossary($"| stored block | A block with something to show. | `FrameVideoBlockMap.{name}` |");

            List<string> problems = FindProblems(glossary, new[] { BlockMapWith(line) }, new string[0]);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains($"FrameVideoBlockMap.{name}", problems[0]);
        }

        [Test]
        public void FindProblems_TermInTwoRows_Fails()
        {
            // "Stored Block" and "stored block" are the same term, also when each one is in its own table.
            string glossary = Glossary("| stored block | A block with something to show. | `FrameVideoBlockMap` |")
                + Glossary("| Stored Block | A block that the stream keeps. | `FrameVideoBlockMap` |");

            List<string> problems = FindProblems(glossary, new[] { BlockMapWith("") }, new string[0]);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("\"Stored Block\"", problems[0]);
        }

        [TestCase("| stored block | Marked by `FrameVideoBlockMap`. | the block map |")]
        [TestCase("| stored block | Marked by `FrameVideoBlockMap`. | |")]
        [TestCase("| stored block | Marked by `FrameVideoBlockMap`. |")]
        public void FindProblems_RowThatNamesNothingInTheCode_Fails(string row)
        {
            // Only the third column counts, so a name in the description isn't enough.
            List<string> problems = FindProblems(Glossary(row), new[] { BlockMapWith("") }, new string[0]);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("\"stored block\"", problems[0]);
        }

        [Test]
        public void FindProblems_TableWithOtherColumns_IsIgnored()
        {
            // The second table repeats the term and names a missing type, but its columns aren't the glossary's.
            string glossary = Glossary("| stored block | A block with something to show. | `FrameVideoBlockMap` |")
                + "| Word | Where it means something else | Write this |\n|---|---|---|\n| stored block | A kept one. | `FrameVideoKeptMap` |\n";

            List<string> problems = FindProblems(glossary, new[] { BlockMapWith("") }, new string[0]);

            CollectionAssert.IsEmpty(problems);
        }

        [Test]
        public void FindProblems_NoGlossaryTable_Fails()
        {
            // A misspelled column would hide every row, so a glossary without rows is a problem of its own.
            const string Misspelled = "| Term | What it is | In code |\n|---|---|---|\n| stored block | A kept one. | `FrameVideoKeptMap` |\n";

            List<string> problems = FindProblems(Misspelled, new[] { BlockMapWith("") }, new string[0]);

            Assert.AreEqual(1, problems.Count);
            StringAssert.Contains("| Term | What it is | In the code |", problems[0]);
        }

        static string Glossary(string row)
        {
            return "Some words.\n\n| Term | What it is | In the code |\n|---|---|---|\n" + row + "\n\n";
        }

        static string BlockMapWith(string line)
        {
            return "static class FrameVideoBlockMap\n{\n    static void FindStoredBlocks() { }\n    " + line + "\n}\n";
        }

        static string FindRepoRoot([CallerFilePath] string testPath = "")
        {
            for (DirectoryInfo folder = new FileInfo(testPath).Directory; folder != null; folder = folder.Parent)
            {
                bool isRoot = File.Exists(Path.Combine(folder.FullName, "GLOSSARY.md")) && Directory.Exists(Path.Combine(folder.FullName, "Assets"));
                if (isRoot)
                    return folder.FullName;
            }

            Assert.Fail($"No folder above {testPath} holds both GLOSSARY.md and Assets. Put GLOSSARY.md back in the root of the repo.");
            return null;
        }

        static List<string> FindProblems(string glossary, IEnumerable<string> sources, ICollection<string> shaderFiles)
        {
            HashSet<string> types = new HashSet<string>();
            HashSet<string> members = new HashSet<string>();

            foreach (string source in sources)
            {
                AddDeclarations(RemoveCommentsAndLiterals(source), "", types, members);
            }

            List<string> problems = new List<string>();
            HashSet<string> terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach ((string term, string code) in ReadRows(glossary))
            {
                if (!terms.Add(term))
                    problems.Add($"\"{term}\" has more than one row in GLOSSARY.md. Merge them into one.");

                MatchCollection names = Regex.Matches(code, "`([^`]+)`");
                if (names.Count == 0)
                    problems.Add($"\"{term}\" names nothing in the code. Add the type, the member or the shader file to its third column in GLOSSARY.md, in backticks.");

                foreach (Match match in names)
                {
                    string name = match.Groups[1].Value;
                    if (!IsInTheCode(name, types, members, shaderFiles))
                        problems.Add($"\"{term}\" names {name}, which isn't in Assets/Runtime or Assets/Editor. Write its new name in GLOSSARY.md, or delete the row if the code no longer has it.");
                }
            }

            if (terms.Count == 0)
                problems.Add("GLOSSARY.md has no rows to check. Give its tables exactly these columns: | Term | What it is | In the code |");

            return problems;
        }

        static List<(string term, string code)> ReadRows(string glossary)
        {
            List<(string term, string code)> rows = new List<(string term, string code)>();
            bool isInTable = false;
            bool isGlossaryTable = false;

            foreach (string line in glossary.Split('\n'))
            {
                string row = line.Trim();
                if (!row.StartsWith("|"))
                {
                    isInTable = false;
                    continue;
                }

                if (!isInTable)
                {
                    isInTable = true;
                    isGlossaryTable = Regex.IsMatch(row, @"^\|\s*Term\s*\|\s*What it is\s*\|\s*In the code\s*\|$");
                    continue;
                }

                bool isDivider = Regex.IsMatch(row, @"^[|\s:-]+$");
                bool isTermRow = isGlossaryTable && !isDivider;
                if (!isTermRow)
                    continue;

                // Don't split at \| because Markdown writes a pipe inside a cell that way.
                string[] cells = Regex.Split(row, @"(?<!\\)\|");
                string code = "";
                if (cells.Length > 3)
                    code = cells[3];

                // Skip cell 0, which is empty because the row starts with a pipe.
                rows.Add((cells[1].Trim(), code));
            }

            return rows;
        }

        static bool IsInTheCode(string name, HashSet<string> types, HashSet<string> members, ICollection<string> shaderFiles)
        {
            if (ShaderExtensions.Contains(Path.GetExtension(name)))
                return shaderFiles.Contains(name);

            // Compare only the end, because a row can leave out the outer type.
            string ending = "." + name;
            if (types.Any(type => type.EndsWith(ending, StringComparison.Ordinal)))
                return true;

            return name.Contains('.') && members.Any(member => member.EndsWith(ending, StringComparison.Ordinal));
        }

        static string RemoveCommentsAndLiterals(string code)
        {
            const string Comment = @"//.*|/\*[\s\S]*?\*/";
            const string Character = @"'(?:\\.|[^'\\\n])+'";
            const string PlainString = @"""(?:\\.|[^""\\\n])*""";
            const string VerbatimString = @"\$?@\$?""(?:""""|[^""])*""";
            const string InterpolatedString = @"\$""(?:\\.|\{\{|\{(?:" + PlainString + @"|[^{}""])*\}|[^""\\{])*""";

            // Match them all in one pass because a string can hold // and a comment can hold a quote.
            string pattern = string.Join("|", Comment, Character, VerbatimString, InterpolatedString, PlainString);
            return Regex.Replace(code, pattern, " ");
        }

        static void AddDeclarations(string code, string scope, HashSet<string> types, HashSet<string> members)
        {
            string typePattern = @"\b(?:class|struct|enum|interface)\s+(?<name>\w+)[^{;]*" + Enclosed(@"\{", @"\}")
                + @"|\bdelegate\s[^;(){}]*?(?<name>\w+)\s*(?:<[^<>]*>)?\s*(?=\()";

            foreach (Match type in Regex.Matches(code, typePattern))
            {
                string path = scope + "." + type.Groups["name"].Value;
                types.Add(path);
                AddDeclarations(type.Groups["inside"].Value, path, types, members);
            }

            bool isOutsideTypes = scope.Length == 0;
            if (isOutsideTypes)
                return;

            // Cut everything that isn't a declared name.
            string own = Regex.Replace(code, typePattern, ";") + ";";
            own = Regex.Replace(own, Enclosed(@"\[", @"\]"), " ");
            own = Regex.Replace(own, Enclosed(@"\{", @"\}"), ";");
            own = Regex.Replace(own, Enclosed(@"\(", @"\)"), "()");

            // Cut type arguments before values because their commas would end a value early.
            const string TypeArguments = @"<[\w\s,.?()]*>";
            while (Regex.IsMatch(own, TypeArguments))
            {
                own = Regex.Replace(own, TypeArguments, " ");
            }

            own = Regex.Replace(own, "=[^,;]*", "");

            foreach (Match member in Regex.Matches(own, @"(\w+)\s*[,;(]"))
            {
                members.Add(scope + "." + member.Groups[1].Value);
            }
        }

        static string Enclosed(string open, string close)
        {
            // Count the depth because the text inside can hold the same brackets.
            return $"{open}(?<inside>(?>[^{open}{close}]+|{open}(?<depth>)|{close}(?<-depth>))*(?(depth)(?!))){close}";
        }
    }
}
