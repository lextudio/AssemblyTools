using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using LeXtudio.Metadata.Mutable;
using Xunit;

namespace LeXtudio.Metadata.Mutable.Tests
{
    /// <summary>
    /// Rewrites the RoundTripFixture program without changing anything: no metadata may be lost
    /// or altered, and the rewritten program must behave like the original.
    /// </summary>
    public class FixtureRoundTripTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "fixturert-" + Guid.NewGuid().ToString("N"));

        public FixtureRoundTripTests()
        {
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static string Source => Path.Combine(AppContext.BaseDirectory, "RoundTripFixture.dll");

        private string Rewrite(Action<MutableAssemblyDefinition>? change = null)
        {
            var target = Path.Combine(_directory, "RoundTripFixture.dll");
            using (var assembly = MutableAssemblyDefinition.ReadAssembly(Source))
            {
                change?.Invoke(assembly);
                assembly.Write(target);
            }

            File.Copy(Path.ChangeExtension(Source, ".runtimeconfig.json"), Path.ChangeExtension(target, ".runtimeconfig.json"));
            return target;
        }

        [Fact]
        public void NoMetadataIsLostOrAltered()
        {
            var expected = MetadataDump.Read(Source);
            var actual = MetadataDump.Read(Rewrite());

            var missing = Subtract(expected, actual);
            var added = Subtract(actual, expected);
            Assert.True(
                missing.Count == 0 && added.Count == 0,
                $"missing ({missing.Count}):\n  {string.Join("\n  ", missing)}\nadded ({added.Count}):\n  {string.Join("\n  ", added)}");
        }

        [Fact]
        public void ReferenceTablesHaveNoDuplicates()
        {
            using var pe = new PEReader(File.OpenRead(Rewrite()));
            var md = pe.GetMetadataReader();
            var references = md.TypeReferences
                .Select(handle => md.GetTypeReference(handle))
                .Select(r => (MetadataTokens.GetToken(r.ResolutionScope), md.GetString(r.Namespace), md.GetString(r.Name)))
                .ToList();

            Assert.Equal(references.Distinct().Count(), references.Count);
        }

        [Fact]
        public void LocalTypesAreNotReferencedThroughTypeRefs()
        {
            using var pe = new PEReader(File.OpenRead(Rewrite()));
            var md = pe.GetMetadataReader();
            var local = md.TypeReferences
                .Select(handle => md.GetTypeReference(handle))
                .Where(r => r.ResolutionScope.IsNil || r.ResolutionScope.Kind == HandleKind.ModuleDefinition)
                .Select(r => md.GetString(r.Name))
                .ToList();

            Assert.Empty(local);
        }

        /// <summary>
        /// After a rename, attribute values are encoded from the model instead of copied.
        /// </summary>
        [Fact]
        public void ReencodedAttributesKeepTheirMeaning()
        {
            var target = Rewrite(assembly =>
            {
                var type = assembly.MainModule.Types.Single(t => t.Name == "Annotated");
                Assert.NotEmpty(type.CustomAttributes);
                foreach (var attribute in type.CustomAttributes)
                {
                    typeof(MutableCustomAttribute)
                        .GetField("_originalValue", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(attribute, null);
                }
            });

            Assert.Equal(Run(Source), Run(target));
        }

        [Fact]
        public void RewrittenProgramBehavesLikeTheOriginal()
        {
            Assert.Equal(Run(Source), Run(Rewrite()));
        }

        private static List<string> Subtract(List<string> left, List<string> right)
        {
            var counts = right.GroupBy(line => line).ToDictionary(g => g.Key, g => g.Count());
            var result = new List<string>();
            foreach (var line in left)
            {
                if (counts.TryGetValue(line, out var count) && count > 0)
                {
                    counts[line] = count - 1;
                }
                else
                {
                    result.Add(line);
                }
            }

            return result;
        }

        private static string Run(string assembly)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(assembly);
            start.Environment["DOTNET_ROLL_FORWARD"] = "Major";

            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output.Replace("\r\n", "\n") + "exit " + process.ExitCode + (process.ExitCode == 0 ? "" : "\n" + error.Result);
        }
    }
}
