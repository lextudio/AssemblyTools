using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;
using LeXtudio.Metadata.Mutable;

namespace LeXtudio.Metadata.Mutable.Tests
{
    public class MutablePdbRoundTripTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "pdbrt-" + Guid.NewGuid().ToString("N"));

        public MutablePdbRoundTripTests()
        {
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { }
        }

        private static string SourceAssembly => typeof(MutableAssemblyDefinition).Assembly.Location;

        private static IEnumerable<MutableTypeDefinition> AllTypes(IEnumerable<MutableTypeDefinition> types)
        {
            foreach (var type in types)
            {
                yield return type;
                foreach (var nested in AllTypes(type.NestedTypes))
                {
                    yield return nested;
                }
            }
        }

        /// <summary>Reads (type::method#overload -> sequence points) straight from a PE/PDB pair.</summary>
        private static Dictionary<string, List<(int Offset, bool Hidden, int Line, int Column, int EndLine, int EndColumn, string Doc)>> ReadPoints(string dll, string pdb)
        {
            using var peStream = File.OpenRead(dll);
            using var pe = new PEReader(peStream);
            var md = pe.GetMetadataReader();
            using var pdbStream = File.OpenRead(pdb);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
            var pdbReader = provider.GetMetadataReader();

            var result = new Dictionary<string, List<(int, bool, int, int, int, int, string)>>();
            var seen = new Dictionary<string, int>();
            foreach (var handle in md.MethodDefinitions)
            {
                var method = md.GetMethodDefinition(handle);
                var type = md.GetTypeDefinition(method.GetDeclaringType());
                var key = md.GetString(type.Namespace) + "." + md.GetString(type.Name) + "::" + md.GetString(method.Name);
                seen.TryGetValue(key, out var n);
                seen[key] = n + 1;
                key += "#" + n + "@" + MetadataTokens.GetRowNumber(method.GetDeclaringType());

                var info = pdbReader.GetMethodDebugInformation(handle.ToDebugInformationHandle());
                var list = new List<(int, bool, int, int, int, int, string)>();
                foreach (var sp in info.GetSequencePoints())
                {
                    list.Add((sp.Offset, sp.IsHidden, sp.StartLine, sp.StartColumn, sp.EndLine, sp.EndColumn,
                        pdbReader.GetString(pdbReader.GetDocument(sp.Document).Name)));
                }

                result[key] = list;
            }

            return result;
        }

        [Fact]
        public void ReaderLoadsSequencePointsAndScopes()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var bodies = AllTypes(assembly.MainModule.Types).SelectMany(t => t.Methods).Where(m => m.Body != null).Select(m => m.Body).ToList();

            Assert.Contains(bodies, b => b.SequencePoints.Count > 0);
            Assert.Contains(bodies, b => b.Scopes.Any(s => s.Variables.Count > 0));
            Assert.All(bodies.SelectMany(b => b.SequencePoints), sp => Assert.NotNull(sp.Instruction));
        }

        [Fact]
        public void ReaderIgnoresSymbolsUnlessRequested()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly);
            var bodies = AllTypes(assembly.MainModule.Types).SelectMany(t => t.Methods).Where(m => m.Body != null).Select(m => m.Body);
            Assert.All(bodies, b => Assert.Empty(b.SequencePoints));
        }

        [Fact]
        public void WritesStandalonePdbMatchingTheImage()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var output = Path.Combine(_directory, "out.dll");
            assembly.Write(output, new MutableWriterParameters { WriteSymbols = true });

            var pdb = Path.Combine(_directory, "out.pdb");
            Assert.True(File.Exists(pdb));

            // The debug directory must point at the PDB and the ids must match.
            using var peStream = File.OpenRead(output);
            using var pe = new PEReader(peStream);
            Assert.Contains(pe.ReadDebugDirectory(), e => e.Type == DebugDirectoryEntryType.CodeView);
            Assert.Contains(pe.ReadDebugDirectory(), e => e.Type == DebugDirectoryEntryType.PdbChecksum);
            Assert.True(pe.TryOpenAssociatedPortablePdb(output, p => File.Exists(p) ? File.OpenRead(p) : null, out var provider, out _));
            provider!.Dispose();
        }

        [Fact]
        public void SequencePointsSurviveRoundTripUnchanged()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var output = Path.Combine(_directory, "out.dll");
            assembly.Write(output, new MutableWriterParameters { WriteSymbols = true });

            var original = ReadPoints(SourceAssembly, Path.ChangeExtension(SourceAssembly, "pdb"));
            var rewritten = ReadPoints(output, Path.Combine(_directory, "out.pdb"));

            Assert.Equal(original.Count, rewritten.Count);
            Assert.True(original.Values.Sum(v => v.Count) > 100);
            foreach (var pair in original)
            {
                Assert.True(rewritten.ContainsKey(pair.Key), pair.Key);
                Assert.Equal(pair.Value, rewritten[pair.Key]);
            }
        }

        [Fact]
        public void LocalNamesAreOmittedUnlessRequested()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var plain = Path.Combine(_directory, "plain.dll");
            var named = Path.Combine(_directory, "named.dll");
            assembly.Write(plain, new MutableWriterParameters { WriteSymbols = true });
            assembly.Write(named, new MutableWriterParameters { WriteSymbols = true, WriteLocalNames = true });

            Assert.Equal(0, CountLocalVariables(Path.Combine(_directory, "plain.pdb")));
            Assert.True(CountLocalVariables(Path.Combine(_directory, "named.pdb")) > 0);
        }

        [Fact]
        public void CanEmbedSymbols()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var output = Path.Combine(_directory, "embedded.dll");
            assembly.Write(output, new MutableWriterParameters { WriteSymbols = true, EmbedSymbols = true });

            Assert.False(File.Exists(Path.Combine(_directory, "embedded.pdb")));
            using var peStream = File.OpenRead(output);
            using var pe = new PEReader(peStream);
            Assert.Contains(pe.ReadDebugDirectory(), e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
        }

        [Fact]
        public void ReplacedInstructionKeepsItsSequencePoint()
        {
            var assembly = MutableAssemblyDefinition.ReadAssembly(SourceAssembly, new MutableReaderParameters { ReadSymbols = true });
            var body = AllTypes(assembly.MainModule.Types).SelectMany(t => t.Methods)
                .Where(m => m.Body != null && m.Body.SequencePoints.Count > 0).Select(m => m.Body).First();
            var point = body.SequencePoints[0];
            var old = point.Instruction;

            var processor = new MutableILProcessor(body);
            var replacement = new MutableInstruction(MutableOpCodes.Nop);
            processor.Replace(old, replacement);

            Assert.Same(replacement, point.Instruction);
        }

        private static int CountLocalVariables(string pdbPath)
        {
            using var stream = File.OpenRead(pdbPath);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
            return provider.GetMetadataReader().LocalVariables.Count;
        }
    }
}
