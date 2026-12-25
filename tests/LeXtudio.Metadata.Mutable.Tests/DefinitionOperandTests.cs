using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace LeXtudio.Metadata.Mutable.Tests
{
    // Bodies are read after all members are declared: an operand with a definition token is the definition itself,
    // wherever its type is in the metadata.
    public class DefinitionOperandTests
    {
        public class User
        {
            public static int Run() => Later.Number + Later.Text.Length;
        }

        public class Later
        {
            public static string Text = "abc";
            public static int Number = 4;
            public static int Get() => Number;
            public static T Echo<T>(T value) => value;
        }

        public class Caller
        {
            public static int Run() => Later.Get() + Later.Echo(1) + new Implementation().GetHashCode();
        }

        public interface IContract
        {
            void Act();
        }

        public class Implementation : IContract
        {
            void IContract.Act() { }
        }

        [Fact]
        public void FieldOfALaterTypeIsReadAsDefinition()
        {
            var assembly = new MutableAssemblyReader().Read(typeof(User).Assembly.Location, new MutableReaderParameters { ReadMethodBodies = true });

            var operands = FieldOperands(assembly);

            Assert.Equal(2, operands.Count);
            Assert.All(operands, instruction => Assert.IsType<MutableFieldDefinition>(instruction.Operand));
        }

        [Fact]
        public void EveryMemberOfTheModuleIsReadAsDefinition()
        {
            var assembly = new MutableAssemblyReader().Read(typeof(User).Assembly.Location, new MutableReaderParameters { ReadMethodBodies = true });

            var types = assembly.MainModule.Types.SelectMany(WithNestedTypes).ToList();
            var operands = types.SelectMany(type => type.Methods).Where(method => method.Body != null)
                .SelectMany(method => method.Body.Instructions).Select(instruction => instruction.Operand)
                .Select(operand => operand is MutableGenericInstanceMethod instance ? instance.ElementMethod : operand).ToList();

            Assert.Empty(operands.OfType<MutableFieldReference>().Where(field => field.DeclaringType is MutableTypeDefinition && field is not MutableFieldDefinition));
            Assert.Empty(operands.OfType<MutableMethodReference>().Where(method => method.DeclaringType is MutableTypeDefinition && method is not MutableMethodDefinition));
            var implementation = Assert.Single(FindType(assembly, nameof(Implementation)).MethodImplementations);
            Assert.IsType<MutableMethodDefinition>(implementation.MethodBody);
            Assert.IsType<MutableMethodDefinition>(implementation.MethodDeclaration);
        }

        private static IEnumerable<MutableTypeDefinition> WithNestedTypes(MutableTypeDefinition type) =>
            type.NestedTypes.SelectMany(WithNestedTypes).Prepend(type);

        [Fact]
        public void MemberReferenceToAFieldIsMatchedByNameAndType()
        {
            var directory = Directory.CreateTempSubdirectory("definition_operands_").FullName;
            try
            {
                var path = Path.Combine(directory, "Fields.dll");
                var assembly = new MutableAssemblyReader().Read(typeof(User).Assembly.Location, new MutableReaderParameters { ReadMethodBodies = true });
                var later = FindType(assembly, nameof(Later));
                foreach (var field in later.Fields)
                    field.Name = "A";
                foreach (var instruction in FieldOperands(assembly))
                    instruction.Operand = new MutableFieldReference("A", ((MutableFieldReference)instruction.Operand!).FieldType, later);
                assembly.MainModule.FileName = path;
                new MutableAssemblyWriter(assembly).Write(path);

                var operands = FieldOperands(new MutableAssemblyReader().Read(path, new MutableReaderParameters { ReadMethodBodies = true }));

                Assert.All(operands, instruction => Assert.IsType<MutableFieldDefinition>(instruction.Operand));
                Assert.Equal(new[] { "System.Int32", "System.String" },
                    operands.Select(instruction => ((MutableFieldReference)instruction.Operand!).FieldType.FullName));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void TheFileIsNotKeptOpenAfterReading()
        {
            var path = Path.GetTempFileName();
            try
            {
                File.Copy(typeof(User).Assembly.Location, path, true);

                var assembly = new MutableAssemblyReader().Read(path);

                // .NET applies FileShare.None on every platform, so this fails while the reader holds the file.
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                GC.KeepAlive(assembly);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static MutableTypeDefinition FindType(MutableAssemblyDefinition assembly, string name) =>
            assembly.MainModule.Types.Single(type => type.Name == nameof(DefinitionOperandTests)).NestedTypes.Single(type => type.Name == name);

        private static List<MutableInstruction> FieldOperands(MutableAssemblyDefinition assembly) =>
            FindType(assembly, nameof(User)).Methods.Single(method => method.Name == nameof(User.Run)).Body.Instructions
                .Where(instruction => instruction.Operand is MutableFieldReference).ToList();
    }
}
