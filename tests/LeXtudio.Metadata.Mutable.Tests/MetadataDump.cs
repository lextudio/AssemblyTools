using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace LeXtudio.Metadata.Mutable.Tests
{
    /// <summary>
    /// Describes everything in an assembly's metadata as text lines that name things instead of
    /// numbering them, so that two assemblies can be compared although their tokens differ.
    /// </summary>
    internal sealed class MetadataDump : ISignatureTypeProvider<string, object?>
    {
        private static readonly Dictionary<short, OpCode> OpCodeMap = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (OpCode)f.GetValue(null)!)
            .ToDictionary(o => o.Value);

        private readonly PEReader _pe;
        private readonly MetadataReader _md;
        private readonly List<string> _lines = new();
        private readonly Dictionary<InterfaceImplementationHandle, string> _interfaces = new();
        private readonly Dictionary<GenericParameterConstraintHandle, string> _constraints = new();
        private readonly Dictionary<GenericParameterHandle, string> _genericParameters = new();
        private readonly Dictionary<ParameterHandle, string> _parameters = new();

        private MetadataDump(PEReader pe)
        {
            _pe = pe;
            _md = pe.GetMetadataReader();
        }

        public static List<string> Read(string path)
        {
            using var pe = new PEReader(ImmutableArray.Create(System.IO.File.ReadAllBytes(path)));
            var dump = new MetadataDump(pe);
            dump.Dump();
            dump._lines.Sort(StringComparer.Ordinal);
            return dump._lines;
        }

        private void Add(string line) => _lines.Add(line);

        private string Str(StringHandle handle) => _md.GetString(handle);

        private string Blob(BlobHandle handle) => handle.IsNil ? "" : Convert.ToHexString(_md.GetBlobBytes(handle));

        private void Dump()
        {
            var headers = _pe.PEHeaders;
            var peHeader = headers.PEHeader!;
            Add($"PE machine={headers.CoffHeader.Machine} characteristics={headers.CoffHeader.Characteristics}");
            Add($"PE dllCharacteristics={peHeader.DllCharacteristics} subsystem={peHeader.Subsystem} magic={peHeader.Magic} corflags={headers.CorHeader!.Flags}");
            if (headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress != 0)
            {
                Add("PE entry=" + Entity(MetadataTokens.EntityHandle(headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress)));
            }

            var assembly = _md.GetAssemblyDefinition();
            Add($"Assembly {Str(assembly.Name)} {assembly.Version} {assembly.Flags} {assembly.HashAlgorithm} key={Blob(assembly.PublicKey)} culture={Str(assembly.Culture)}");
            Add("Module " + Str(_md.GetModuleDefinition().Name));

            foreach (var handle in _md.AssemblyReferences)
            {
                var reference = _md.GetAssemblyReference(handle);
                Add($"AssemblyRef {Str(reference.Name)} {reference.Version} {reference.Flags} token={Blob(reference.PublicKeyOrToken)} culture={Str(reference.Culture)}");
            }

            foreach (var handle in _md.ExportedTypes)
            {
                var exported = _md.GetExportedType(handle);
                Add($"ExportedType {ExportedName(handle)} {exported.Attributes}");
            }

            foreach (var handle in _md.ManifestResources)
            {
                var resource = _md.GetManifestResource(handle);
                var data = "";
                if (resource.Implementation.IsNil)
                {
                    var section = _pe.GetSectionData(headers.CorHeader.ResourcesDirectory.RelativeVirtualAddress);
                    var reader = section.GetReader((int)resource.Offset, section.Length - (int)resource.Offset);
                    data = Convert.ToHexString(reader.ReadBytes(reader.ReadInt32()));
                }

                Add($"Resource {Str(resource.Name)} {resource.Attributes} {data}");
            }

            foreach (var handle in _md.TypeDefinitions)
            {
                DumpType(handle);
            }

            foreach (var handle in _md.DeclarativeSecurityAttributes)
            {
                var security = _md.GetDeclarativeSecurityAttribute(handle);
                Add($"DeclSecurity {Entity(security.Parent)} {security.Action} {Blob(security.PermissionSet)}");
            }

            foreach (var handle in _md.CustomAttributes)
            {
                var attribute = _md.GetCustomAttribute(handle);
                Add($"CustomAttribute on {Entity(attribute.Parent)}: {Entity(attribute.Constructor)} {Blob(attribute.Value)}");
            }

            foreach (var table in new[]
            {
                TableIndex.TypeDef, TableIndex.Field, TableIndex.MethodDef, TableIndex.Param, TableIndex.InterfaceImpl,
                TableIndex.Constant, TableIndex.CustomAttribute, TableIndex.FieldMarshal, TableIndex.DeclSecurity,
                TableIndex.ClassLayout, TableIndex.FieldLayout, TableIndex.Event, TableIndex.Property,
                TableIndex.MethodSemantics, TableIndex.MethodImpl, TableIndex.ModuleRef, TableIndex.ImplMap,
                TableIndex.FieldRva, TableIndex.File, TableIndex.ExportedType, TableIndex.ManifestResource,
                TableIndex.NestedClass, TableIndex.GenericParam, TableIndex.GenericParamConstraint,
            })
            {
                Add($"Rows {table}={_md.GetTableRowCount(table)}");
            }
        }

        private void DumpType(TypeDefinitionHandle handle)
        {
            var type = _md.GetTypeDefinition(handle);
            var name = TypeName(handle);
            var layout = type.GetLayout();
            var baseType = type.BaseType.IsNil ? "" : Entity(type.BaseType);
            Add($"Type {name} {type.Attributes} : {baseType} layout={layout.PackingSize}/{layout.Size}");
            DumpGenericParameters(name, type.GetGenericParameters());

            foreach (var implementationHandle in type.GetInterfaceImplementations())
            {
                var line = $"{name} implements {Entity(_md.GetInterfaceImplementation(implementationHandle).Interface)}";
                _interfaces[implementationHandle] = line;
                Add(line);
            }

            foreach (var implementationHandle in type.GetMethodImplementations())
            {
                var implementation = _md.GetMethodImplementation(implementationHandle);
                Add($"MethodImpl {name}: {Entity(implementation.MethodBody)} overrides {Entity(implementation.MethodDeclaration)}");
            }

            foreach (var fieldHandle in type.GetFields())
            {
                var field = _md.GetFieldDefinition(fieldHandle);
                var rva = field.GetRelativeVirtualAddress();
                Add($"Field {Entity(fieldHandle)} {field.Attributes} offset={field.GetOffset()} constant={Constant(field.GetDefaultValue())} marshal={Blob(field.GetMarshallingDescriptor())} rva={(rva != 0)}");
            }

            foreach (var methodHandle in type.GetMethods())
            {
                DumpMethod(methodHandle);
            }

            foreach (var propertyHandle in type.GetProperties())
            {
                var property = _md.GetPropertyDefinition(propertyHandle);
                var signature = property.DecodeSignature(this, null);
                var accessors = property.GetAccessors();
                Add($"Property {Entity(propertyHandle)} {Signature(signature)} {property.Attributes} get={Optional(accessors.Getter)} set={Optional(accessors.Setter)} constant={Constant(property.GetDefaultValue())}");
            }

            foreach (var eventHandle in type.GetEvents())
            {
                var @event = _md.GetEventDefinition(eventHandle);
                var accessors = @event.GetAccessors();
                Add($"Event {Entity(eventHandle)} {Entity(@event.Type)} {@event.Attributes} add={Optional(accessors.Adder)} remove={Optional(accessors.Remover)} raise={Optional(accessors.Raiser)}");
            }
        }

        private void DumpGenericParameters(string owner, GenericParameterHandleCollection handles)
        {
            foreach (var handle in handles)
            {
                var parameter = _md.GetGenericParameter(handle);
                var line = $"{owner} generic {parameter.Index} {Str(parameter.Name)}";
                _genericParameters[handle] = line;
                Add($"{line} {parameter.Attributes}");

                foreach (var constraintHandle in parameter.GetConstraints())
                {
                    var constraint = $"{line} constraint {Entity(_md.GetGenericParameterConstraint(constraintHandle).Type)}";
                    _constraints[constraintHandle] = constraint;
                    Add(constraint);
                }
            }
        }

        private void DumpMethod(MethodDefinitionHandle handle)
        {
            var method = _md.GetMethodDefinition(handle);
            var name = Entity(handle);
            Add($"Method {name} {method.Attributes} impl={method.ImplAttributes} body={(method.RelativeVirtualAddress != 0)}");
            DumpGenericParameters(name, method.GetGenericParameters());

            foreach (var parameterHandle in method.GetParameters())
            {
                var parameter = _md.GetParameter(parameterHandle);
                var line = $"{name} param {parameter.SequenceNumber}";
                _parameters[parameterHandle] = line;
                Add($"{line} {Str(parameter.Name)} {parameter.Attributes} constant={Constant(parameter.GetDefaultValue())} marshal={Blob(parameter.GetMarshallingDescriptor())}");
            }

            var import = method.GetImport();
            if (!import.Module.IsNil)
            {
                Add($"{name} import {Str(_md.GetModuleReference(import.Module).Name)}!{Str(import.Name)} {import.Attributes}");
            }

            if (method.RelativeVirtualAddress == 0)
            {
                return;
            }

            var body = _pe.GetMethodBody(method.RelativeVirtualAddress);
            var locals = body.LocalSignature.IsNil
                ? ""
                : string.Join(",", _md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(this, null));
            Add($"{name} body maxstack={body.MaxStack} initlocals={body.LocalVariablesInitialized} locals=({locals})");
            Add($"{name} il {Instructions(body.GetILReader())}");
            foreach (var region in body.ExceptionRegions)
            {
                var catchType = region.CatchType.IsNil ? "" : Entity(region.CatchType);
                Add($"{name} {region.Kind} try={region.TryOffset}+{region.TryLength} handler={region.HandlerOffset}+{region.HandlerLength} filter={region.FilterOffset} {catchType}");
            }
        }

        private string Instructions(BlobReader reader)
        {
            var result = new List<string>();
            while (reader.RemainingBytes > 0)
            {
                var offset = reader.Offset;
                short value = reader.ReadByte();
                if (value == 0xFE)
                {
                    value = unchecked((short)(0xFE00 | reader.ReadByte()));
                }

                var opCode = OpCodeMap[value];
                var operand = opCode.OperandType switch
                {
                    OperandType.InlineNone => "",
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => reader.ReadByte().ToString(),
                    OperandType.InlineVar => reader.ReadUInt16().ToString(),
                    OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR => reader.ReadInt32().ToString(),
                    OperandType.InlineI8 or OperandType.InlineR => reader.ReadInt64().ToString(),
                    OperandType.InlineSwitch => string.Join(",", Enumerable.Range(0, reader.ReadInt32()).Select(_ => reader.ReadInt32()).ToArray()),
                    OperandType.InlineString => "\"" + _md.GetUserString(MetadataTokens.UserStringHandle(reader.ReadInt32() & 0xFFFFFF)) + "\"",
                    _ => Entity(MetadataTokens.EntityHandle(reader.ReadInt32())),
                };
                result.Add($"{offset}:{opCode.Name} {operand}");
            }

            return string.Join("; ", result);
        }

        private string Optional(MethodDefinitionHandle handle) => handle.IsNil ? "" : Entity(handle);

        private string Constant(ConstantHandle handle)
        {
            if (handle.IsNil)
            {
                return "";
            }

            var constant = _md.GetConstant(handle);
            return constant.TypeCode + ":" + Blob(constant.Value);
        }

        private string ExportedName(ExportedTypeHandle handle)
        {
            var exported = _md.GetExportedType(handle);
            var name = Str(exported.Namespace) + "." + Str(exported.Name);
            return exported.Implementation.Kind == HandleKind.ExportedType
                ? ExportedName((ExportedTypeHandle)exported.Implementation) + "+" + name
                : Entity(exported.Implementation) + name;
        }

        private string TypeName(TypeDefinitionHandle handle)
        {
            var type = _md.GetTypeDefinition(handle);
            var declaring = type.GetDeclaringType();
            var name = Str(type.Namespace) + "." + Str(type.Name);
            return declaring.IsNil ? name : TypeName(declaring) + "+" + name;
        }

        private string ReferenceName(TypeReferenceHandle handle)
        {
            var reference = _md.GetTypeReference(handle);
            var name = Str(reference.Namespace) + "." + Str(reference.Name);
            return reference.ResolutionScope.Kind == HandleKind.TypeReference
                ? ReferenceName((TypeReferenceHandle)reference.ResolutionScope) + "+" + name
                : Entity(reference.ResolutionScope) + name;
        }

        private string Entity(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    return TypeName((TypeDefinitionHandle)handle);
                case HandleKind.TypeReference:
                    return ReferenceName((TypeReferenceHandle)handle);
                case HandleKind.TypeSpecification:
                    return _md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null);
                case HandleKind.AssemblyReference:
                    return "[" + Str(_md.GetAssemblyReference((AssemblyReferenceHandle)handle).Name) + "]";
                case HandleKind.ModuleDefinition:
                    return "[module]";
                case HandleKind.AssemblyDefinition:
                    return "[assembly]";
                case HandleKind.ModuleReference:
                    return "[.module " + Str(_md.GetModuleReference((ModuleReferenceHandle)handle).Name) + "]";
                case HandleKind.FieldDefinition:
                {
                    var field = _md.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return $"{TypeName(field.GetDeclaringType())}::{Str(field.Name)} {field.DecodeSignature(this, null)}";
                }
                case HandleKind.MethodDefinition:
                {
                    var method = _md.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return $"{TypeName(method.GetDeclaringType())}::{Str(method.Name)}{Signature(method.DecodeSignature(this, null))}";
                }
                case HandleKind.MemberReference:
                {
                    var member = _md.GetMemberReference((MemberReferenceHandle)handle);
                    var signature = member.GetKind() == MemberReferenceKind.Method
                        ? Signature(member.DecodeMethodSignature(this, null))
                        : " " + member.DecodeFieldSignature(this, null);
                    return $"{Entity(member.Parent)}::{Str(member.Name)}{signature}";
                }
                case HandleKind.MethodSpecification:
                {
                    var specification = _md.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return $"{Entity(specification.Method)}<<{string.Join(",", specification.DecodeSignature(this, null))}>>";
                }
                case HandleKind.StandaloneSignature:
                    return "calli " + Signature(_md.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(this, null));
                case HandleKind.PropertyDefinition:
                {
                    var propertyHandle = (PropertyDefinitionHandle)handle;
                    var owner = _md.TypeDefinitions.First(t => _md.GetTypeDefinition(t).GetProperties().Contains(propertyHandle));
                    return $"{TypeName(owner)}::property {Str(_md.GetPropertyDefinition(propertyHandle).Name)}";
                }
                case HandleKind.EventDefinition:
                {
                    var eventHandle = (EventDefinitionHandle)handle;
                    var owner = _md.TypeDefinitions.First(t => _md.GetTypeDefinition(t).GetEvents().Contains(eventHandle));
                    return $"{TypeName(owner)}::event {Str(_md.GetEventDefinition(eventHandle).Name)}";
                }
                case HandleKind.Parameter:
                    return _parameters[(ParameterHandle)handle];
                case HandleKind.InterfaceImplementation:
                    return _interfaces[(InterfaceImplementationHandle)handle];
                case HandleKind.GenericParameter:
                    return _genericParameters[(GenericParameterHandle)handle];
                case HandleKind.GenericParameterConstraint:
                    return _constraints[(GenericParameterConstraintHandle)handle];
                default:
                    return handle.Kind.ToString();
            }
        }

        private static string Signature(MethodSignature<string> signature)
        {
            var parameters = signature.ParameterTypes.ToList();
            if (signature.RequiredParameterCount < parameters.Count)
            {
                parameters.Insert(signature.RequiredParameterCount, "...");
            }

            return $"<{signature.GenericParameterCount}>({string.Join(",", parameters)}):{signature.ReturnType} [{signature.Header.CallingConvention}{(signature.Header.IsInstance ? " instance" : "")}]";
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Kind(rawTypeKind) + TypeName(handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Kind(rawTypeKind) + ReferenceName(handle);
        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) =>
            $"{elementType}[{shape.Rank};{string.Join(",", shape.Sizes)};{string.Join(",", shape.LowerBounds)}]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => "pinned " + elementType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            $"{genericType}<{string.Join(",", typeArguments)}>";
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "method " + Signature(signature);
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";

        private static string Kind(byte rawTypeKind) => rawTypeKind == (byte)SignatureTypeKind.ValueType ? "valuetype " : "";
    }
}
