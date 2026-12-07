using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Writes mutable assemblies to PE files using System.Reflection.Metadata.
    /// This replaces the need for legacy Cecil AssemblyDefinition.Write().
    /// </summary>
    /// <remarks>
    /// <para>
    /// The writer translates the mutable object model to SRM's MetadataBuilder
    /// and uses PEBuilder to produce the final PE file. This is a complete
    /// Re-implementation of assembly writing without any Cecil dependency.
    /// </para>
    /// <para>
    /// The writing process:
    /// <list type="number">
    /// <item>Build metadata tables (types, methods, fields, etc.)</item>
    /// <item>Encode all IL method bodies</item>
    /// <item>Encode all resources</item>
    /// <item>Create PE headers and sections</item>
    /// <item>Write to output stream</item>
    /// </list>
    /// </para>
    /// </remarks>
    public class MutableAssemblyWriter
    {
        private readonly MutableAssemblyDefinition _assembly;
        private readonly MutableWriterParameters _parameters;
        
        private MetadataBuilder _metadata;
        private BlobBuilder _ilStream;
        private BlobBuilder _managedResources;
        private BlobBuilder _mappedFieldData;
        private MethodBodyStreamEncoder _methodBodyEncoder;
        private string _symbolFilePath;
        private Dictionary<MutableMethodBody, (StandaloneSignatureHandle LocalSignature, int CodeSize)> _debugBodies;
        private AssemblyDefinitionHandle _assemblyDefHandle;
        private ModuleDefinitionHandle _moduleDefHandle;
        
        // Handle mappings for cross-references
        private Dictionary<MutableTypeDefinition, TypeDefinitionHandle> _typeDefHandles;
        private Dictionary<MutableMethodDefinition, MethodDefinitionHandle> _methodDefHandles;
        private Dictionary<MutableFieldDefinition, FieldDefinitionHandle> _fieldDefHandles;
        private Dictionary<MutablePropertyDefinition, PropertyDefinitionHandle> _propertyDefHandles;
        private Dictionary<MutableEventDefinition, EventDefinitionHandle> _eventDefHandles;
        private Dictionary<MutableParameterDefinition, ParameterHandle> _parameterHandles;
        private Dictionary<MutableGenericParameter, GenericParameterHandle> _genericParameterHandles;
        private Dictionary<MutableTypeReference, EntityHandle> _typeRefHandles;
        private Dictionary<MutableMethodReference, EntityHandle> _methodRefHandles;
        private Dictionary<MutableFieldReference, EntityHandle> _fieldRefHandles;
        private Dictionary<MutableAssemblyNameReference, AssemblyReferenceHandle> _asmRefHandles;
        private Dictionary<MutableModuleReference, ModuleReferenceHandle> _modRefHandles;
        private Dictionary<string, ModuleReferenceHandle> _modRefNameHandles;
        private Dictionary<string, UserStringHandle> _userStringHandles;
        private Dictionary<MutableInterfaceImplementation, InterfaceImplementationHandle> _interfaceHandles;
        private Dictionary<MutableGenericParameterConstraint, GenericParameterConstraintHandle> _constraintHandles;
        // Rows of the reference tables, so that equal references share a row.
        private Dictionary<(EntityHandle Scope, StringHandle Namespace, StringHandle Name), TypeReferenceHandle> _typeRefRows;
        private Dictionary<BlobHandle, TypeSpecificationHandle> _typeSpecRows;
        private Dictionary<(EntityHandle Parent, StringHandle Name, BlobHandle Signature), MemberReferenceHandle> _memberRefRows;
        private Dictionary<(EntityHandle Method, BlobHandle Signature), MethodSpecificationHandle> _methodSpecRows;
        private Dictionary<BlobHandle, StandaloneSignatureHandle> _standaloneRows;
        private Dictionary<(EntityHandle Declaring, string Namespace, string Name), TypeDefinitionHandle> _localTypes;
        private List<MutableTypeDefinition> _orderedTypes;
        private Dictionary<MutableMethodDefinition, int> _methodBodyOffsets;

        /// <summary>
        /// Initializes a new writer for the specified assembly.
        /// </summary>
        public MutableAssemblyWriter(MutableAssemblyDefinition assembly, MutableWriterParameters parameters = null)
        {
            _assembly = assembly ?? throw new ArgumentNullException(nameof(assembly));
            _parameters = parameters ?? new MutableWriterParameters();
        }

        /// <summary>
        /// Writes the assembly to the specified file path.
        /// </summary>
        public void Write(string fileName)
        {
            using var stream = new FileStream(fileName, FileMode.Create, FileAccess.Write);
            _symbolFilePath = _parameters.WriteSymbols && _parameters.SymbolStream == null && !_parameters.EmbedSymbols
                ? Path.ChangeExtension(fileName, "pdb")
                : null;
            Write(stream);
        }

        /// <summary>
        /// Writes the assembly to the specified stream.
        /// </summary>
        public void Write(Stream stream)
        {
            InitializeBuilders();
            
            var module = _assembly.MainModule;
            
            // Create assembly definition
            if (_assembly.Name != null)
            {
                WriteAssemblyDefinition();
            }

            // Create module definition
            WriteModuleDefinition();
            
            // Write assembly references
            WriteAssemblyReferences();
            WriteModuleReferences();
            
            // First pass: create type definitions (forward declarations)
            WriteTypeDefinitionsFirstPass();

            // Precompute member handles for IL encoding.
            PrecomputeMemberHandles();

            // Encode method bodies before emitting method definitions.
            WriteMethodBodies();
            
            // Second pass: fill in type members
            WriteTypeDefinitionsSecondPass();

            // Write generic parameters after type/method definitions are available.
            WriteAllGenericParameters();

            // Custom attributes
            WriteCustomAttributes();

            WriteSecurityDeclarations();
            WriteExportedTypes();

            // Encode managed resources (embedded/linked)
            WriteResources();
            
            // Create the PE file
            WritePEFile(stream);
        }

        private void InitializeBuilders()
        {
            _metadata = new MetadataBuilder();
            _ilStream = new BlobBuilder();
            _managedResources = new BlobBuilder();
            _mappedFieldData = new BlobBuilder();
            _methodBodyEncoder = new MethodBodyStreamEncoder(_ilStream);
            _assemblyDefHandle = default;
            _moduleDefHandle = default;
            
            _typeDefHandles = new Dictionary<MutableTypeDefinition, TypeDefinitionHandle>();
            _methodDefHandles = new Dictionary<MutableMethodDefinition, MethodDefinitionHandle>();
            _fieldDefHandles = new Dictionary<MutableFieldDefinition, FieldDefinitionHandle>();
            _propertyDefHandles = new Dictionary<MutablePropertyDefinition, PropertyDefinitionHandle>();
            _eventDefHandles = new Dictionary<MutableEventDefinition, EventDefinitionHandle>();
            _parameterHandles = new Dictionary<MutableParameterDefinition, ParameterHandle>();
            _genericParameterHandles = new Dictionary<MutableGenericParameter, GenericParameterHandle>();
            _typeRefHandles = new Dictionary<MutableTypeReference, EntityHandle>();
            _methodRefHandles = new Dictionary<MutableMethodReference, EntityHandle>();
            _fieldRefHandles = new Dictionary<MutableFieldReference, EntityHandle>();
            _asmRefHandles = new Dictionary<MutableAssemblyNameReference, AssemblyReferenceHandle>();
            _modRefHandles = new Dictionary<MutableModuleReference, ModuleReferenceHandle>();
            _modRefNameHandles = new Dictionary<string, ModuleReferenceHandle>(StringComparer.Ordinal);
            _userStringHandles = new Dictionary<string, UserStringHandle>();
            _interfaceHandles = new Dictionary<MutableInterfaceImplementation, InterfaceImplementationHandle>();
            _constraintHandles = new Dictionary<MutableGenericParameterConstraint, GenericParameterConstraintHandle>();
            _typeRefRows = new Dictionary<(EntityHandle, StringHandle, StringHandle), TypeReferenceHandle>();
            _typeSpecRows = new Dictionary<BlobHandle, TypeSpecificationHandle>();
            _memberRefRows = new Dictionary<(EntityHandle, StringHandle, BlobHandle), MemberReferenceHandle>();
            _methodSpecRows = new Dictionary<(EntityHandle, BlobHandle), MethodSpecificationHandle>();
            _standaloneRows = new Dictionary<BlobHandle, StandaloneSignatureHandle>();
            _localTypes = new Dictionary<(EntityHandle, string, string), TypeDefinitionHandle>();
            _orderedTypes = new List<MutableTypeDefinition>();
            _methodBodyOffsets = new Dictionary<MutableMethodDefinition, int>();
            _debugBodies = new Dictionary<MutableMethodBody, (StandaloneSignatureHandle LocalSignature, int CodeSize)>();
        }

        private void WriteAssemblyDefinition()
        {
            var name = _assembly.Name;
            _assemblyDefHandle = _metadata.AddAssembly(
                _metadata.GetOrAddString(name.Name),
                name.Version,
                _metadata.GetOrAddString(name.Culture ?? ""),
                name.PublicKey != null && name.PublicKey.Length > 0 
                    ? _metadata.GetOrAddBlob(name.PublicKey) 
                    : default,
                (AssemblyFlags)name.Attributes,
                (AssemblyHashAlgorithm)name.HashAlgorithm);
        }

        private void WriteModuleDefinition()
        {
            var module = _assembly.MainModule;
            _moduleDefHandle = _metadata.AddModule(
                0, // Generation
                _metadata.GetOrAddString(module.Name),
                _metadata.GetOrAddGuid(module.Mvid != Guid.Empty ? module.Mvid : Guid.NewGuid()),
                default, // EncId
                default); // EncBaseId
        }

        private void WriteAssemblyReferences()
        {
            var module = _assembly.MainModule;
            foreach (var asmRef in module.AssemblyReferences)
            {
                var handle = _metadata.AddAssemblyReference(
                    _metadata.GetOrAddString(asmRef.Name),
                    asmRef.Version,
                    _metadata.GetOrAddString(asmRef.Culture ?? ""),
                    asmRef.PublicKeyToken != null && asmRef.PublicKeyToken.Length > 0
                        ? _metadata.GetOrAddBlob(asmRef.PublicKeyToken)
                        : default,
                    (AssemblyFlags)asmRef.Attributes,
                    default); // HashValue
                
                _asmRefHandles[asmRef] = handle;
            }
        }

        private void WriteModuleReferences()
        {
            var module = _assembly.MainModule;
            foreach (var modRef in module.ModuleReferences)
            {
                GetOrAddModuleReferenceHandle(modRef);
            }
        }

        private void WriteTypeDefinitionsFirstPass()
        {
            var module = _assembly.MainModule;

            // Preserve original TypeDef row order when available so MethodDef/FieldDef
            // handles remain stable across a read/write round trip.
            _orderedTypes.Clear();
            CollectTypes(module.Types, _orderedTypes);

            // Types synthesized during obfuscation (for example the helper types
            // produced by string hiding) have MetadataToken == 0. For those,
            // CompareTypeDefinitionOrder falls back to a namespace/name comparison,
            // which makes the ordering inconsistent (not a total order) and can move a
            // nested type ahead of its declaring type. CreateTypeDefinition() then
            // cannot attach the nested type and writes it as a top-level type, which
            // produces invalid metadata ("Could not load type ... format is invalid").
            //
            // Assign synthesized types stable tokens that sort after all original
            // types so the comparator stays consistent and the original ordering
            // (which already places declaring types before their nested types) is kept.
            var maxToken = 0;
            foreach (var type in _orderedTypes)
            {
                if (type.MetadataToken > maxToken)
                    maxToken = type.MetadataToken;
            }

            var syntheticToken = maxToken + 1;
            foreach (var type in _orderedTypes)
            {
                if (type.MetadataToken == 0)
                    type.MetadataToken = syntheticToken++;
            }

            _orderedTypes.Sort(CompareTypeDefinitionOrder);

            // TypeDef rows follow this order. Assign the handles up front so that a base type
            // declared later is still referred to by its definition.
            for (int i = 0; i < _orderedTypes.Count; i++)
            {
                var type = _orderedTypes[i];
                var handle = MetadataTokens.TypeDefinitionHandle(i + 1);
                _typeDefHandles[type] = handle;

                var declaring = type.DeclaringType is MutableTypeDefinition parent && _typeDefHandles.TryGetValue(parent, out var parentHandle)
                    ? (EntityHandle)parentHandle
                    : default;
                _localTypes[(declaring, declaring.IsNil ? type.Namespace ?? string.Empty : string.Empty, type.Name)] = handle;
            }

            var fieldIndex = 1;
            var methodIndex = 1;
            foreach (var type in _orderedTypes)
            {
                CreateTypeDefinition(type, fieldIndex, methodIndex);
                fieldIndex += type.Fields.Count;
                methodIndex += type.Methods.Count;
            }
        }

        private void PrecomputeMemberHandles()
        {
            _fieldDefHandles.Clear();
            _methodDefHandles.Clear();

            var fieldIndex = 1;
            var methodIndex = 1;
            foreach (var type in _orderedTypes)
            {
                foreach (var field in type.Fields)
                {
                    _fieldDefHandles[field] = MetadataTokens.FieldDefinitionHandle(fieldIndex++);
                }

                foreach (var method in type.Methods)
                {
                    _methodDefHandles[method] = MetadataTokens.MethodDefinitionHandle(methodIndex++);
                }
            }
        }

        private void CollectTypes(IEnumerable<MutableTypeDefinition> types, List<MutableTypeDefinition> result)
        {
            foreach (var type in types)
            {
                result.Add(type);
                CollectTypes(type.NestedTypes, result);
            }
        }

        private static int CompareTypeDefinitionOrder(MutableTypeDefinition left, MutableTypeDefinition right)
        {
            if (ReferenceEquals(left, right))
                return 0;

            if (left == null)
                return -1;

            if (right == null)
                return 1;

            var leftToken = left.MetadataToken;
            var rightToken = right.MetadataToken;
            if (leftToken != 0 && rightToken != 0)
                return leftToken.CompareTo(rightToken);

            var leftIsModule = left.Name == "<Module>" && string.IsNullOrEmpty(left.Namespace);
            var rightIsModule = right.Name == "<Module>" && string.IsNullOrEmpty(right.Namespace);
            if (leftIsModule != rightIsModule)
                return leftIsModule ? -1 : 1;

            var namespaceComparison = string.Compare(left.Namespace, right.Namespace, StringComparison.Ordinal);
            if (namespaceComparison != 0)
                return namespaceComparison;

            return string.Compare(left.Name, right.Name, StringComparison.Ordinal);
        }

        private void CreateTypeDefinition(MutableTypeDefinition type, int firstFieldIndex, int firstMethodIndex)
        {
            // Compute field and method list indices based on type order.
            var firstField = MetadataTokens.FieldDefinitionHandle(firstFieldIndex);
            var firstMethod = MetadataTokens.MethodDefinitionHandle(firstMethodIndex);
            
            var baseType = type.BaseType != null ? GetTypeHandle(type.BaseType) : default;
            
            var handle = _metadata.AddTypeDefinition(
                type.Attributes,
                _metadata.GetOrAddString(type.Namespace ?? ""),
                _metadata.GetOrAddString(type.Name),
                baseType,
                firstField,
                firstMethod);
            
            _typeDefHandles[type] = handle;

            if (type.PackingSize > 0 || type.ClassSize > 0)
            {
                _metadata.AddTypeLayout(handle, (ushort)type.PackingSize, (uint)type.ClassSize);
            }
            
            // Add nested type relationship
            if (type.DeclaringType is MutableTypeDefinition declaringTypeDef && _typeDefHandles.TryGetValue(declaringTypeDef, out var declaringHandle))
            {
                _metadata.AddNestedType(handle, declaringHandle);
            }
        }

        private void WriteTypeDefinitionsSecondPass()
        {
            foreach (var type in _orderedTypes)
            {
                if (!_typeDefHandles.TryGetValue(type, out var typeHandle))
                {
                    continue;
                }

                WriteTypeFields(type);
                WriteTypeMethods(type);
                WriteTypeMethodImplementations(type, typeHandle);
                WriteTypeInterfaces(type, typeHandle);
                WriteTypeProperties(type, typeHandle);
                WriteTypeEvents(type, typeHandle);
            }
        }

        private void WriteTypeFields(MutableTypeDefinition type)
        {
            foreach (var field in type.Fields)
            {
                WriteFieldDefinition(field);
            }
        }

        private void WriteTypeMethods(MutableTypeDefinition type)
        {
            foreach (var method in type.Methods)
            {
                WriteMethodDefinition(method);
            }
        }

        private void WriteTypeMethodImplementations(MutableTypeDefinition type, TypeDefinitionHandle typeHandle)
        {
            foreach (var impl in type.MethodImplementations)
            {
                var bodyHandle = GetMethodHandleForImpl(impl.MethodBody);
                var declarationHandle = GetMethodHandleForImpl(impl.MethodDeclaration);
                if (bodyHandle.IsNil || declarationHandle.IsNil)
                    continue;

                _metadata.AddMethodImplementation(typeHandle, bodyHandle, declarationHandle);
            }
        }

        private void WriteTypeInterfaces(MutableTypeDefinition type, TypeDefinitionHandle typeHandle)
        {
            foreach (var iface in type.Interfaces)
            {
                var ifaceHandle = GetTypeHandle(iface.InterfaceType);
                _interfaceHandles[iface] = _metadata.AddInterfaceImplementation(typeHandle, ifaceHandle);
            }
        }

        private void WriteTypeProperties(MutableTypeDefinition type, TypeDefinitionHandle typeHandle)
        {
            if (type.Properties.Count == 0)
                return;

            _metadata.AddPropertyMap(typeHandle,
                MetadataTokens.PropertyDefinitionHandle(_metadata.GetRowCount(TableIndex.Property) + 1));

            foreach (var prop in type.Properties)
            {
                WritePropertyDefinition(prop);
            }
        }

        private void WriteTypeEvents(MutableTypeDefinition type, TypeDefinitionHandle typeHandle)
        {
            if (type.Events.Count == 0)
                return;

            _metadata.AddEventMap(typeHandle,
                MetadataTokens.EventDefinitionHandle(_metadata.GetRowCount(TableIndex.Event) + 1));

            foreach (var evt in type.Events)
            {
                WriteEventDefinition(evt);
            }
        }

        private void WriteFieldDefinition(MutableFieldDefinition field)
        {
            var signature = EncodeFieldSignature(field.FieldType);
            
            var handle = _metadata.AddFieldDefinition(
                field.MarshalDescriptor != null
                    ? field.Attributes | FieldAttributes.HasFieldMarshal
                    : field.Attributes & ~FieldAttributes.HasFieldMarshal,
                _metadata.GetOrAddString(field.Name),
                _metadata.GetOrAddBlob(signature));

            _fieldDefHandles[field] = handle;

            if (field.MarshalDescriptor != null)
            {
                _metadata.AddMarshallingDescriptor(handle, _metadata.GetOrAddBlob(field.MarshalDescriptor));
            }

            // Re-emit FieldLayout table entries for explicit-layout fields.
            if (field.Offset >= 0)
            {
                _metadata.AddFieldLayout(handle, field.Offset);
            }
            
            // Write constant if present
            if (field.Constant != null || (field.Attributes & FieldAttributes.HasDefault) != 0)
            {
                _metadata.AddConstant(handle, field.Constant);
            }
            
            // Write initial value (RVA) if present
            if (field.InitialValue != null && field.InitialValue.Length > 0)
            {
                AlignMappedFieldData(4);
                var offset = _mappedFieldData.Count;
                _mappedFieldData.WriteBytes(field.InitialValue);
                _metadata.AddFieldRelativeVirtualAddress(handle, offset);
            }
        }

        private void AlignMappedFieldData(int alignment)
        {
            var remainder = _mappedFieldData.Count % alignment;
            if (remainder == 0)
                return;

            _mappedFieldData.WriteBytes(0, alignment - remainder);
        }

        private void WriteMethodDefinition(MutableMethodDefinition method)
        {
            var signature = EncodeMethodSignature(method);
            var bodyOffset = -1;
            if (CanWriteBody(method) && _methodBodyOffsets.TryGetValue(method, out var offset))
            {
                bodyOffset = offset;
            }
            
            // RVA derived from encoded method body (0 for abstract/external).
            var handle = _metadata.AddMethodDefinition(
                method.Attributes,
                method.ImplAttributes,
                _metadata.GetOrAddString(method.Name),
                _metadata.GetOrAddBlob(signature),
                bodyOffset,
                MetadataTokens.ParameterHandle(_metadata.GetRowCount(TableIndex.Param) + 1));
            
            _methodDefHandles[method] = handle;
            WriteMethodImport(method, handle);
            
            // Write parameters; sequence number 0 is the return value and comes first.
            if (method.ReturnParameter != null)
            {
                WriteParameter(method.ReturnParameter, 0);
            }

            foreach (var param in method.Parameters)
            {
                if (!param.NeedsNoMetadataRow)
                {
                    WriteParameter(param, param.Index + 1); // Sequence number is 1-based
                }
            }
        }

        private void WriteParameter(MutableParameterDefinition param, int sequenceNumber)
        {
            var paramHandle = _metadata.AddParameter(
                param.MarshalDescriptor != null
                    ? param.Attributes | ParameterAttributes.HasFieldMarshal
                    : param.Attributes & ~ParameterAttributes.HasFieldMarshal,
                string.IsNullOrEmpty(param.Name) ? default : _metadata.GetOrAddString(param.Name),
                sequenceNumber);

            _parameterHandles[param] = paramHandle;

            if (param.MarshalDescriptor != null)
            {
                _metadata.AddMarshallingDescriptor(paramHandle, _metadata.GetOrAddBlob(param.MarshalDescriptor));
            }

            if (param.DefaultValue != null || (param.Attributes & ParameterAttributes.HasDefault) != 0)
            {
                _metadata.AddConstant(paramHandle, param.DefaultValue);
            }
        }

        private void WriteMethodImport(MutableMethodDefinition method, MethodDefinitionHandle methodHandle)
        {
            if (!method.IsPInvokeImpl)
                return;

            var info = method.PInvokeInfo;
            if (info?.Module == null || string.IsNullOrEmpty(info.Module.Name))
            {
                return;
            }

            var moduleRefHandle = GetOrAddModuleReferenceHandle(info.Module);
            if (moduleRefHandle.IsNil)
            {
                return;
            }

            var importName = string.IsNullOrEmpty(info.EntryPoint) ? method.Name : info.EntryPoint;
            _metadata.AddMethodImport(
                methodHandle,
                (MethodImportAttributes)info.Attributes,
                _metadata.GetOrAddString(importName),
                moduleRefHandle);
        }

        private ModuleReferenceHandle GetOrAddModuleReferenceHandle(MutableModuleReference moduleReference)
        {
            if (moduleReference == null || string.IsNullOrEmpty(moduleReference.Name))
            {
                return default;
            }

            if (_modRefHandles.TryGetValue(moduleReference, out var existing))
            {
                return existing;
            }

            if (_modRefNameHandles.TryGetValue(moduleReference.Name, out var existingByName))
            {
                _modRefHandles[moduleReference] = existingByName;
                return existingByName;
            }

            var handle = _metadata.AddModuleReference(_metadata.GetOrAddString(moduleReference.Name));
            _modRefHandles[moduleReference] = handle;
            _modRefNameHandles[moduleReference.Name] = handle;
            return handle;
        }

        private void WriteMethodBodies()
        {
            _methodBodyOffsets.Clear();

            foreach (var kvp in _methodDefHandles)
            {
                var method = kvp.Key;
                if (!CanWriteBody(method))
                    continue;

                
                var offset = EncodeMethodBody(method.Body);
                _methodBodyOffsets[method] = offset;
            }
        }

        private static bool CanWriteBody(MutableMethodDefinition method)
        {
            if (method == null || method.Body == null)
                return false;

            if (method.IsAbstract || method.IsPInvokeImpl || method.IsRuntime)
                return false;


            // Only emit IL bodies for IL methods.
            if ((method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                return false;

            return true;
        }

        private int EncodeMethodBody(MutableMethodBody body)
        {
            // Calculate locals signature if present
            StandaloneSignatureHandle localSig = default;
            if (body.Variables.Count > 0)
            {
                var localsEncoder = new BlobBuilder();
                var encoder = new BlobEncoder(localsEncoder);
                
                var localsBuilder = encoder.LocalVariableSignature(body.Variables.Count);
                foreach (var variable in body.Variables)
                {
                    var variableType = variable.VariableType;
                    var isPinned = variable.IsPinned;
                    if (variableType is MutablePinnedType pinnedType)
                    {
                        variableType = pinnedType.ElementType;
                        isPinned = true;
                    }

                    EncodeTypeToBuilder(localsBuilder.AddVariable().Type(isPinned: isPinned), variableType);
                }
                
                localSig = AddStandaloneSignature(localsEncoder);
            }
            
            // Encode IL
            var ilBytes = EncodeIL(body);
            var codeSize = ilBytes.Length;

            if (_parameters.WriteSymbols)
            {
                _debugBodies[body] = (localSig, codeSize);
            }

            // Reserve method body and exception region storage in the stream.
            var attributes = body.InitLocals ? MethodBodyAttributes.InitLocals : MethodBodyAttributes.None;
            var methodBody = _methodBodyEncoder.AddMethodBody(
                codeSize,
                body.MaxStackSize,
                body.ExceptionHandlers?.Count ?? 0,
                HasSmallExceptionRegions(body, codeSize),
                localSig,
                attributes);

            // Copy encoded IL into the reserved instruction blob.
            if (codeSize > 0)
            {
                var seg = methodBody.Instructions.GetBytes();
                Array.Copy(ilBytes, 0, seg.Array, seg.Offset, codeSize);
            }

            // Encode exception regions if present
            if (body.ExceptionHandlers != null && body.ExceptionHandlers.Count > 0)
            {
                var regionEncoder = methodBody.ExceptionRegions;
                foreach (var eh in body.ExceptionHandlers)
                {
                    int tryStart = GetExceptionBoundaryOffset(body, eh.TryStart, 0);
                    int tryEnd = GetExceptionBoundaryOffset(body, eh.TryEnd, codeSize);
                    int handlerStart = GetExceptionBoundaryOffset(body, eh.HandlerStart, 0);
                    int handlerEnd = GetExceptionBoundaryOffset(body, eh.HandlerEnd, codeSize);
                    int tryLength = tryEnd - tryStart;
                    int handlerLength = handlerEnd - handlerStart;

                    if (tryStart < 0 || tryLength < 0 || (tryStart + tryLength) > codeSize)
                        throw new InvalidOperationException($"Invalid try region: start={tryStart}, end={tryEnd}, codeSize={codeSize}");

                    if (handlerStart < 0 || handlerLength < 0 || (handlerStart + handlerLength) > codeSize)
                        throw new InvalidOperationException($"Invalid handler region: start={handlerStart}, end={handlerEnd}, codeSize={codeSize}");

                    switch (eh.HandlerType)
                    {
                        case MutableExceptionHandlerType.Catch:
                            var catchHandle = GetTypeHandle(eh.CatchType);
                            regionEncoder.AddCatch(tryStart, tryLength, handlerStart, handlerLength, catchHandle);
                            break;
                        case MutableExceptionHandlerType.Filter:
                            int filterOffset = GetExceptionBoundaryOffset(body, eh.FilterStart, handlerStart);
                            regionEncoder.AddFilter(tryStart, tryLength, handlerStart, handlerLength, filterOffset);
                            break;
                        case MutableExceptionHandlerType.Finally:
                            regionEncoder.AddFinally(tryStart, tryLength, handlerStart, handlerLength);
                            break;
                        case MutableExceptionHandlerType.Fault:
                            regionEncoder.AddFault(tryStart, tryLength, handlerStart, handlerLength);
                            break;
                        default:
                            regionEncoder.AddCatch(tryStart, tryLength, handlerStart, handlerLength, default);
                            break;
                    }
                }
            }

            return methodBody.Offset;
        }

        private byte[] EncodeIL(MutableMethodBody body)
        {
            // First pass: calculate offsets
            var totalSize = AssignInstructionOffsets(body.Instructions);
            
            // Second pass: encode
            var bytes = new List<byte>(totalSize);
            
            foreach (var instruction in body.Instructions)
            {
                EncodeInstruction(bytes, body, instruction);
            }
            
            return bytes.ToArray();
        }

        private static int AssignInstructionOffsets(IReadOnlyList<MutableInstruction> instructions)
        {
            int offset = 0;
            foreach (var instruction in instructions)
            {
                instruction.Offset = offset;
                offset += instruction.GetSize();
            }

            return offset;
        }

        private void EncodeInstruction(List<byte> bytes, MutableMethodBody body, MutableInstruction instruction)
        {
            // Encode opcode
            if (instruction.OpCode.Size == 2)
            {
                bytes.Add((byte)(instruction.OpCode.Value >> 8));
                bytes.Add((byte)(instruction.OpCode.Value & 0xFF));
            }
            else
            {
                bytes.Add((byte)instruction.OpCode.Value);
            }

            // Encode operand
            EncodeOperand(bytes, body, instruction);
        }

        private void EncodeOperand(List<byte> bytes, MutableMethodBody body, MutableInstruction instruction)
        {
            switch (instruction.OpCode.OperandType)
            {
                case MutableOperandType.InlineNone:
                    break;
                    
                case MutableOperandType.ShortInlineBrTarget:
                    WriteShortBranchTarget(bytes, instruction);
                    break;
                    
                case MutableOperandType.InlineBrTarget:
                    WriteBranchTarget(bytes, instruction);
                    break;
                    
                case MutableOperandType.ShortInlineI:
                    if (instruction.Operand is sbyte sb)
                        bytes.Add((byte)sb);
                    else if (instruction.Operand is byte b)
                        bytes.Add(b);
                    else
                        bytes.Add(0);
                    break;
                    
                case MutableOperandType.InlineI:
                    WriteInt32(bytes, instruction.Operand is int i ? i : 0);
                    break;
                    
                case MutableOperandType.InlineI8:
                    WriteInt64(bytes, instruction.Operand is long l ? l : 0);
                    break;
                    
                case MutableOperandType.ShortInlineR:
                    WriteInt32(bytes, SingleToInt32Bits(instruction.Operand is float f ? f : 0f));
                    break;
                    
                case MutableOperandType.InlineR:
                    WriteInt64(bytes, BitConverter.DoubleToInt64Bits(instruction.Operand is double d ? d : 0d));
                    break;
                    
                case MutableOperandType.InlineString:
                    WriteUserStringToken(bytes, instruction.Operand as string);
                    break;
                    
                case MutableOperandType.InlineMethod:
                    WriteMetadataToken(bytes, GetMethodHandle(instruction.Operand as MutableMethodReference));
                    break;
                    
                case MutableOperandType.InlineField:
                    WriteMetadataToken(bytes, GetFieldHandle(instruction.Operand as MutableFieldReference));
                    break;
                    
                case MutableOperandType.InlineType:
                    WriteMetadataToken(bytes, GetTypeHandle(instruction.Operand as MutableTypeReference));
                    break;
                    
                case MutableOperandType.InlineTok:
                    WriteMetadataToken(bytes, GetTokenHandle(instruction.Operand));
                    break;
                    
                case MutableOperandType.ShortInlineVar:
                    WriteShortInlineIndex(bytes, GetLocalIndex(instruction.Operand));
                    break;
                    
                case MutableOperandType.InlineVar:
                    WriteInlineIndex(bytes, GetLocalIndex(instruction.Operand));
                    break;
                    
                case MutableOperandType.ShortInlineArg:
                    WriteShortInlineIndex(bytes, GetArgumentIndex(body, instruction.Operand));
                    break;
                    
                case MutableOperandType.InlineArg:
                    WriteInlineIndex(bytes, GetArgumentIndex(body, instruction.Operand));
                    break;
                    
                case MutableOperandType.InlineSwitch:
                    WriteSwitchTargets(bytes, instruction);
                    break;
                    
                case MutableOperandType.InlineSig:
                    if (instruction.Operand is not MutableCallSite callSite)
                        throw new InvalidOperationException(
                            $"'{instruction.OpCode.Name}' in '{body.Method?.FullName}' needs a call site operand.");

                    WriteMetadataToken(bytes, AddStandaloneSignature(EncodeCallSite(callSite)));
                    break;
            }
        }

        private static int? GetLocalIndex(object operand)
        {
            if (operand is MutableVariableDefinition variable)
                return variable.Index;

            return GetNumericIndex(operand);
        }

        private static int? GetArgumentIndex(MutableMethodBody body, object operand)
        {
            if (operand is MutableParameterDefinition parameter)
                return parameter.Index + (body.Method?.HasThis == true ? 1 : 0);

            return GetNumericIndex(operand);
        }

        private static int? GetNumericIndex(object operand)
        {
            switch (operand)
            {
                case byte b:
                    return b;
                case sbyte sb:
                    return sb;
                case short s:
                    return s;
                case ushort us:
                    return us;
                case int i:
                    return i;
                default:
                    return null;
            }
        }

        private static void WriteShortBranchTarget(List<byte> bytes, MutableInstruction instruction)
        {
            if (instruction.Operand is MutableInstruction target)
            {
                var off = target.Offset - (instruction.Offset + instruction.GetSize());
                bytes.Add((byte)off);
            }
            else
            {
                bytes.Add(0);
            }
        }

        private void WriteBranchTarget(List<byte> bytes, MutableInstruction instruction)
        {
            if (instruction.Operand is MutableInstruction target)
            {
                // Branch offsets are relative to the next instruction.
                var off = target.Offset - (instruction.Offset + instruction.GetSize());
                WriteInt32(bytes, off);
            }
            else
            {
                WriteInt32(bytes, 0);
            }
        }

        private void WriteUserStringToken(List<byte> bytes, string value)
        {
            var stringHandle = GetOrAddUserString(value ?? string.Empty);
            WriteInt32(bytes, MetadataTokens.GetToken(stringHandle));
        }

        private void WriteMetadataToken(List<byte> bytes, EntityHandle handle)
        {
            WriteInt32(bytes, MetadataTokens.GetToken(handle));
        }

        private static void WriteShortInlineIndex(List<byte> bytes, int? index)
        {
            bytes.Add((byte)(index ?? 0));
        }

        private void WriteInlineIndex(List<byte> bytes, int? index)
        {
            WriteInt16(bytes, (short)(index ?? 0));
        }

        private void WriteSwitchTargets(List<byte> bytes, MutableInstruction instruction)
        {
            if (instruction.Operand is MutableInstruction[] targets)
            {
                WriteInt32(bytes, targets.Length);
                // Switch targets are encoded relative to the end of the switch instruction.
                int baseOffset = instruction.Offset + instruction.GetSize();
                foreach (var t in targets)
                {
                    WriteInt32(bytes, t != null ? t.Offset - baseOffset : 0);
                }
            }
            else
            {
                WriteInt32(bytes, 0);
            }
        }

        private static void WriteInt16(List<byte> bytes, short value)
        {
            unchecked
            {
                bytes.Add((byte)value);
                bytes.Add((byte)(value >> 8));
            }
        }

        private static void WriteInt32(List<byte> bytes, int value)
        {
            unchecked
            {
                bytes.Add((byte)value);
                bytes.Add((byte)(value >> 8));
                bytes.Add((byte)(value >> 16));
                bytes.Add((byte)(value >> 24));
            }
        }

        private static void WriteInt64(List<byte> bytes, long value)
        {
            unchecked
            {
                bytes.Add((byte)value);
                bytes.Add((byte)(value >> 8));
                bytes.Add((byte)(value >> 16));
                bytes.Add((byte)(value >> 24));
                bytes.Add((byte)(value >> 32));
                bytes.Add((byte)(value >> 40));
                bytes.Add((byte)(value >> 48));
                bytes.Add((byte)(value >> 56));
            }
        }

        private static int SingleToInt32Bits(float value)
        {
#if NETFRAMEWORK
            return BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
#else
            return BitConverter.SingleToInt32Bits(value);
#endif
        }

        private void WritePropertyDefinition(MutablePropertyDefinition prop)
        {
            var signature = EncodePropertySignature(prop);
            
            var handle = _metadata.AddProperty(
                prop.Attributes,
                _metadata.GetOrAddString(prop.Name),
                _metadata.GetOrAddBlob(signature));

            _propertyDefHandles[prop] = handle;
            
            // Add method semantics
            if (prop.GetMethod != null && _methodDefHandles.TryGetValue(prop.GetMethod, out var getHandle))
            {
                _metadata.AddMethodSemantics(handle, System.Reflection.MethodSemanticsAttributes.Getter, getHandle);
            }
            if (prop.SetMethod != null && _methodDefHandles.TryGetValue(prop.SetMethod, out var setHandle))
            {
                _metadata.AddMethodSemantics(handle, System.Reflection.MethodSemanticsAttributes.Setter, setHandle);
            }
        }

        private void WriteEventDefinition(MutableEventDefinition evt)
        {
            var eventTypeHandle = GetTypeHandle(evt.EventType);
            
            var handle = _metadata.AddEvent(
                (EventAttributes)0,
                _metadata.GetOrAddString(evt.Name),
                eventTypeHandle);

            _eventDefHandles[evt] = handle;
            
            if (evt.AddMethod != null && _methodDefHandles.TryGetValue(evt.AddMethod, out var addHandle))
            {
                _metadata.AddMethodSemantics(handle, System.Reflection.MethodSemanticsAttributes.Adder, addHandle);
            }
            if (evt.RemoveMethod != null && _methodDefHandles.TryGetValue(evt.RemoveMethod, out var removeHandle))
            {
                _metadata.AddMethodSemantics(handle, System.Reflection.MethodSemanticsAttributes.Remover, removeHandle);
            }
            if (evt.InvokeMethod != null && _methodDefHandles.TryGetValue(evt.InvokeMethod, out var raiseHandle))
            {
                _metadata.AddMethodSemantics(handle, System.Reflection.MethodSemanticsAttributes.Raiser, raiseHandle);
            }
        }

        private void WriteAllGenericParameters()
        {
            var entries = new List<(EntityHandle owner, MutableGenericParameter gp)>();

            foreach (var type in _orderedTypes)
            {
                if (_typeDefHandles.TryGetValue(type, out var typeHandle))
                {
                    foreach (var gp in type.GenericParameters)
                    {
                        entries.Add((typeHandle, gp));
                    }
                }

                foreach (var method in type.Methods)
                {
                    if (_methodDefHandles.TryGetValue(method, out var methodHandle))
                    {
                        foreach (var gp in method.GenericParameters)
                        {
                            entries.Add((methodHandle, gp));
                        }
                    }
                }
            }

            entries.Sort((left, right) =>
            {
                var leftCode = GetTypeOrMethodDefCode(left.owner);
                var rightCode = GetTypeOrMethodDefCode(right.owner);
                if (leftCode != rightCode)
                    return leftCode.CompareTo(rightCode);

                return left.gp.Position.CompareTo(right.gp.Position);
            });

            foreach (var entry in entries)
            {
                var gp = entry.gp;
                var gpHandle = _metadata.AddGenericParameter(
                    entry.owner,
                    (GenericParameterAttributes)gp.GenericParameterAttributes,
                    _metadata.GetOrAddString(gp.Name),
                    gp.Position);
                _genericParameterHandles[gp] = gpHandle;

                foreach (var constraint in gp.Constraints)
                {
                    var constraintType = GetTypeHandle(constraint.ConstraintType);
                    _constraintHandles[constraint] = _metadata.AddGenericParameterConstraint(gpHandle, constraintType);
                }
            }
        }

        private static int GetTypeOrMethodDefCode(EntityHandle owner)
        {
            switch (owner.Kind)
            {
                case HandleKind.TypeDefinition:
                    return MetadataTokens.GetRowNumber((TypeDefinitionHandle)owner) << 1;
                case HandleKind.MethodDefinition:
                    return (MetadataTokens.GetRowNumber((MethodDefinitionHandle)owner) << 1) | 1;
                default:
                    return int.MaxValue;
            }
        }

        private void WriteCustomAttributes()
        {
            WriteAssemblyCustomAttributes();
            WriteModuleCustomAttributes();

            foreach (var typeEntry in _typeDefHandles)
            {
                WriteTypeCustomAttributes(typeEntry.Key, typeEntry.Value);
            }
        }

        private void WriteAssemblyCustomAttributes()
        {
            if (_assemblyDefHandle.IsNil)
                return;

            AddCustomAttributes(_assemblyDefHandle, _assembly.CustomAttributes);
        }

        private void WriteModuleCustomAttributes()
        {
            if (_moduleDefHandle.IsNil)
                return;

            AddCustomAttributes(_moduleDefHandle, _assembly.MainModule.CustomAttributes);
        }

        private void WriteTypeCustomAttributes(MutableTypeDefinition type, TypeDefinitionHandle typeHandle)
        {
            AddCustomAttributes(typeHandle, type.CustomAttributes);
            WriteMethodCustomAttributes(type);
            WriteFieldCustomAttributes(type);
            WriteGenericParameterCustomAttributes(type);
            WritePropertyCustomAttributes(type);
            WriteEventCustomAttributes(type);

            foreach (var implementation in type.Interfaces)
            {
                if (_interfaceHandles.TryGetValue(implementation, out var implementationHandle))
                {
                    AddCustomAttributes(implementationHandle, implementation.CustomAttributes);
                }
            }

            foreach (var constraint in type.GenericParameters.Concat(type.Methods.SelectMany(m => m.GenericParameters))
                         .SelectMany(gp => gp.Constraints))
            {
                if (_constraintHandles.TryGetValue(constraint, out var constraintHandle))
                {
                    AddCustomAttributes(constraintHandle, constraint.CustomAttributes);
                }
            }
        }

        private void WriteMethodCustomAttributes(MutableTypeDefinition type)
        {
            foreach (var method in type.Methods)
            {
                if (_methodDefHandles.TryGetValue(method, out var methodHandle))
                {
                    AddCustomAttributes(methodHandle, method.CustomAttributes);
                }

                if (method.ReturnParameter != null && _parameterHandles.TryGetValue(method.ReturnParameter, out var returnHandle))
                {
                    AddCustomAttributes(returnHandle, method.ReturnParameter.CustomAttributes);
                }

                foreach (var param in method.Parameters)
                {
                    if (_parameterHandles.TryGetValue(param, out var paramHandle))
                    {
                        AddCustomAttributes(paramHandle, param.CustomAttributes);
                    }
                }

                foreach (var gp in method.GenericParameters)
                {
                    if (_genericParameterHandles.TryGetValue(gp, out var gpHandle))
                    {
                        AddCustomAttributes(gpHandle, gp.CustomAttributes);
                    }
                }
            }
        }

        private void WriteFieldCustomAttributes(MutableTypeDefinition type)
        {
            foreach (var field in type.Fields)
            {
                if (_fieldDefHandles.TryGetValue(field, out var fieldHandle))
                {
                    AddCustomAttributes(fieldHandle, field.CustomAttributes);
                }
            }
        }

        private void WriteGenericParameterCustomAttributes(MutableTypeDefinition type)
        {
            foreach (var gp in type.GenericParameters)
            {
                if (_genericParameterHandles.TryGetValue(gp, out var gpHandle))
                {
                    AddCustomAttributes(gpHandle, gp.CustomAttributes);
                }
            }
        }

        private void WritePropertyCustomAttributes(MutableTypeDefinition type)
        {
            foreach (var prop in type.Properties)
            {
                if (_propertyDefHandles.TryGetValue(prop, out var propHandle))
                {
                    AddCustomAttributes(propHandle, prop.CustomAttributes);
                }
            }
        }

        private void WriteEventCustomAttributes(MutableTypeDefinition type)
        {
            foreach (var evt in type.Events)
            {
                if (_eventDefHandles.TryGetValue(evt, out var evtHandle))
                {
                    AddCustomAttributes(evtHandle, evt.CustomAttributes);
                }
            }
        }

        private void AddCustomAttributes(EntityHandle parent, IEnumerable<MutableCustomAttribute> attributes)
        {
            foreach (var attr in attributes)
            {
                AddCustomAttribute(parent, attr);
            }
        }

        private void AddCustomAttribute(EntityHandle parent, MutableCustomAttribute attr)
        {
            try
            {
                var constructor = GetMethodHandle(attr.Constructor);
                var value = attr.TryGetOriginalValue(out var original)
                    ? _metadata.GetOrAddBlob(original)
                    : EncodeCustomAttributeValue(attr);


                _metadata.AddCustomAttribute(
                    parent: parent,
                    constructor: constructor,
                    value: value);
            }
            catch
            {
                LoggerService.Logger.LogDebug($"Custom attribute skipped: {attr?.AttributeTypeName}");
            }
        }

        private BlobHandle EncodeCustomAttributeValue(MutableCustomAttribute attr)
        {
            var builder = new BlobBuilder();

            WriteCustomAttributeProlog(builder);
            WriteCustomAttributeFixedArguments(builder, attr.Constructor, attr.ConstructorArguments);
            WriteCustomAttributeNamedArguments(builder, attr.Fields, attr.Properties);

            return _metadata.GetOrAddBlob(builder);
        }

        private static void WriteCustomAttributeProlog(BlobBuilder builder)
        {
            builder.WriteUInt16(0x0001);
        }

        private void WriteCustomAttributeFixedArguments(
            BlobBuilder builder,
            MutableMethodReference constructor,
            IReadOnlyList<MutableCustomAttributeArgument> args)
        {
            for (int i = 0; i < args.Count; i++)
            {
                MutableCustomAttributeArgument argument = args[i];
                MutableTypeReference expectedType = i < constructor.Parameters.Count
                    ? constructor.Parameters[i].ParameterType
                    : argument?.Type;

                if (expectedType?.FullName == "System.Object")
                {
                    WriteObjectArgument(builder, argument);
                    continue;
                }

                EncodeCustomAttributeArgument(builder, argument);
            }
        }

        private void WriteCustomAttributeNamedArguments(
            BlobBuilder builder,
            IReadOnlyList<MutableCustomAttributeNamedArgument> fields,
            IReadOnlyList<MutableCustomAttributeNamedArgument> properties)
        {
            builder.WriteUInt16((ushort)(fields.Count + properties.Count));

            foreach (var field in fields)
            {
                WriteCustomAttributeNamedArgument(builder, 0x53, field);
            }

            foreach (var prop in properties)
            {
                WriteCustomAttributeNamedArgument(builder, 0x54, prop);
            }
        }

        private void WriteCustomAttributeNamedArgument(
            BlobBuilder builder,
            byte kind,
            MutableCustomAttributeNamedArgument argument)
        {
            builder.WriteByte(kind);
            if (argument.Argument?.IsBoxed == true)
            {
                builder.WriteByte(0x51); // ELEMENT_TYPE_BOXED
                WriteSerializedString(builder, argument.Name);
                WriteObjectArgument(builder, argument.Argument);
                return;
            }

            EncodeCustomAttributeFieldOrPropType(builder, argument.Argument);
            WriteSerializedString(builder, argument.Name);
            EncodeCustomAttributeArgument(builder, argument.Argument);
        }

        // A value for something declared as object: its type, then the value.
        private void WriteObjectArgument(BlobBuilder builder, MutableCustomAttributeArgument argument)
        {
            if (argument?.Type == null || argument.Type.FullName == "System.Object")
            {
                WriteBoxedCustomAttributeArgument(builder, argument?.Value);
                return;
            }

            EncodeCustomAttributeFieldOrPropType(builder, argument);
            EncodeCustomAttributeArgument(builder, argument);
        }

        private void EncodeCustomAttributeArgument(BlobBuilder builder, MutableCustomAttributeArgument arg)
        {
            if (arg?.Type == null)
            {
                if (arg?.Value is MutableTypeReference inferredTypeWithoutExplicitType)
                {
                    WriteSerializedString(builder, GetCustomAttributeTypeName(inferredTypeWithoutExplicitType));
                    return;
                }

                if (arg?.Value is string stringValue)
                {
                    WriteSerializedString(builder, stringValue);
                    return;
                }

                if (TryWritePrimitiveValueFromObject(builder, arg?.Value))
                    return;

                builder.WriteInt32(0);
                return;
            }

            if (arg.Type is MutableArrayType declaredArray)
            {
                if (arg.Value is not IEnumerable<MutableCustomAttributeArgument> elements)
                {
                    builder.WriteInt32(-1); // null array
                    return;
                }

                var items = elements.ToList();
                builder.WriteInt32(items.Count);
                foreach (var item in items)
                {
                    if (declaredArray.ElementType?.FullName == "System.Object")
                        WriteObjectArgument(builder, item);
                    else
                        EncodeCustomAttributeArgument(builder, item);
                }

                return;
            }

            if (arg.Type.FullName == "System.String")
            {
                WriteSerializedString(builder, arg.Value as string);
                return;
            }

            if (arg.Type.FullName == "System.Object")
            {
                WriteBoxedCustomAttributeArgument(builder, arg.Value);
                return;
            }

            if (arg.Type.FullName == "System.Type")
            {
                var typeRef = arg.Value as MutableTypeReference;
                WriteSerializedString(builder, GetCustomAttributeTypeName(typeRef));
                return;
            }

            if (arg.Value is MutableTypeReference inferredTypeValue)
            {
                WriteSerializedString(builder, GetCustomAttributeTypeName(inferredTypeValue));
                return;
            }

            if (arg.Value is IEnumerable<MutableCustomAttributeArgument> arrayArgs)
            {
                var list = arrayArgs.ToList();
                builder.WriteInt32(list.Count);
                foreach (var item in list)
                {
                    EncodeCustomAttributeArgument(builder, item);
                }
                return;
            }

            if (arg.Type.Resolve() is MutableTypeDefinition enumDef && enumDef.IsEnum)
            {
                var underlyingType = enumDef.GetFieldByName("value__")?.FieldType;
                if (underlyingType != null)
                {
                    WritePrimitiveValue(builder, arg.Value, underlyingType);
                }
                else
                {
                    builder.WriteInt32(0);
                }
                return;
            }

            if (arg.Type.IsPrimitive)
            {
                WritePrimitiveValue(builder, arg.Value, arg.Type);
                return;
            }

            if (TryWritePrimitiveValueFromObject(builder, arg.Value))
                return;

            builder.WriteInt32(0);
        }

        private void WriteBoxedCustomAttributeArgument(BlobBuilder builder, object value)
        {
            if (value == null)
            {
                // Null boxed object (for ELEMENT_TYPE_OBJECT) is encoded as 0xFF.
                builder.WriteByte(0xFF);
                return;
            }

            if (value is MutableCustomAttributeArgument nestedArgument)
            {
                EncodeCustomAttributeFieldOrPropType(builder, nestedArgument);
                EncodeCustomAttributeArgument(builder, nestedArgument);
                return;
            }

            if (value is string stringValue)
            {
                builder.WriteByte(0x0e); // ELEMENT_TYPE_STRING
                WriteSerializedString(builder, stringValue);
                return;
            }

            if (value is MutableTypeReference typeReference)
            {
                builder.WriteByte(0x50); // ELEMENT_TYPE_TYPE
                WriteSerializedString(builder, GetCustomAttributeTypeName(typeReference));
                return;
            }

            if (value is Type runtimeType)
            {
                builder.WriteByte(0x50); // ELEMENT_TYPE_TYPE
                WriteSerializedString(builder, runtimeType.AssemblyQualifiedName ?? runtimeType.FullName);
                return;
            }

            if (TryWritePrimitiveTypeFromObject(builder, value))
            {
                TryWritePrimitiveValueFromObject(builder, value);
                return;
            }

            // Preserve metadata validity when encountering unsupported boxed object payloads.
            builder.WriteByte(0xFF);
        }

        private void EncodeCustomAttributeFieldOrPropType(BlobBuilder builder, MutableCustomAttributeArgument argument)
        {
            var type = argument?.Type;
            if (type == null)
            {
                if (argument?.Value is MutableTypeReference)
                {
                    builder.WriteByte(0x50); // ELEMENT_TYPE_TYPE
                    return;
                }

                if (argument?.Value is string)
                {
                    builder.WriteByte(0x0e);
                    return;
                }

                if (TryWritePrimitiveTypeFromObject(builder, argument?.Value))
                    return;

                builder.WriteByte(0x51); // ELEMENT_TYPE_OBJECT
                return;
            }

            if (type is MutableArrayType arrayType)
            {
                builder.WriteByte(0x1d); // ELEMENT_TYPE_SZARRAY
                var first = (argument.Value as IEnumerable<MutableCustomAttributeArgument>)?.FirstOrDefault();
                var elementValue = arrayType.ElementType?.FullName == "System.Object" ? null : first?.Value;
                EncodeCustomAttributeFieldOrPropType(builder, new MutableCustomAttributeArgument(arrayType.ElementType, elementValue));
                return;
            }

            if (argument?.Value is MutableTypeReference)
            {
                builder.WriteByte(0x50); // ELEMENT_TYPE_TYPE
                return;
            }

            // An integral value of a type that is not itself primitive can only be an enum,
            // including one from another assembly that cannot be resolved here.
            var isEnumValue = argument.Value is IConvertible convertible &&
                              convertible.GetTypeCode() >= TypeCode.Boolean &&
                              convertible.GetTypeCode() <= TypeCode.UInt64 &&
                              type.FullName != "System." + convertible.GetTypeCode();
            if (isEnumValue || (type.Resolve() is MutableTypeDefinition enumDef && enumDef.IsEnum))
            {
                builder.WriteByte(0x55); // ELEMENT_TYPE_ENUM
                WriteSerializedString(builder, GetCustomAttributeTypeName(type));
                return;
            }

            // Use switch for compiler-optimized string comparison
            switch (type.FullName)
            {
                case "System.Boolean": builder.WriteByte(0x02); break;
                case "System.Char": builder.WriteByte(0x03); break;
                case "System.SByte": builder.WriteByte(0x04); break;
                case "System.Byte": builder.WriteByte(0x05); break;
                case "System.Int16": builder.WriteByte(0x06); break;
                case "System.UInt16": builder.WriteByte(0x07); break;
                case "System.Int32": builder.WriteByte(0x08); break;
                case "System.UInt32": builder.WriteByte(0x09); break;
                case "System.Int64": builder.WriteByte(0x0a); break;
                case "System.UInt64": builder.WriteByte(0x0b); break;
                case "System.Single": builder.WriteByte(0x0c); break;
                case "System.Double": builder.WriteByte(0x0d); break;
                case "System.String": builder.WriteByte(0x0e); break;
                case "System.Type": builder.WriteByte(0x50); break;
                default: builder.WriteByte(0x51); break; // ELEMENT_TYPE_OBJECT
            }
        }

        private static void WriteSerializedString(BlobBuilder builder, string value)
        {
            if (value == null)
            {
                builder.WriteByte(0xFF);
            }
            else
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(value);
                builder.WriteCompressedInteger(bytes.Length);
                builder.WriteBytes(bytes);
            }
        }

        private string GetCustomAttributeTypeName(MutableTypeReference typeRef)
        {
            if (typeRef == null)
                return null;

            var typeName = GetCustomAttributeTypeNameWithoutAssembly(typeRef);
            var assemblyName = GetCustomAttributeTypeAssemblyName(typeRef);
            return string.IsNullOrEmpty(assemblyName)
                ? typeName
                : $"{typeName}, {assemblyName}";
        }

        private static string GetCustomAttributeTypeNameWithoutAssembly(MutableTypeReference typeRef)
        {
            switch (typeRef)
            {
                case MutableArrayType array:
                    var dimensions = array.Rank == 1 && !array.HasShape ? string.Empty : array.Rank == 1 ? "*" : new string(',', array.Rank - 1);
                    return GetCustomAttributeTypeNameWithoutAssembly(array.ElementType) + "[" + dimensions + "]";
                case MutablePointerType pointer:
                    return GetCustomAttributeTypeNameWithoutAssembly(pointer.ElementType) + "*";
                case MutableByReferenceType byReference:
                    return GetCustomAttributeTypeNameWithoutAssembly(byReference.ElementType) + "&";
                default:
                    return typeRef.FullName?.Replace('/', '+');
            }
        }

        private string GetCustomAttributeTypeAssemblyName(MutableTypeReference typeRef)
        {
            // Arrays, pointers and references belong to the assembly of their element type.
            while (true)
            {
                if (typeRef is MutableArrayType array) typeRef = array.ElementType;
                else if (typeRef is MutablePointerType pointer) typeRef = pointer.ElementType;
                else if (typeRef is MutableByReferenceType byReference) typeRef = byReference.ElementType;
                else break;
            }

            var rootType = typeRef;
            while (rootType?.DeclaringType != null)
            {
                rootType = rootType.DeclaringType;
            }

            if (rootType?.Scope is MutableAssemblyNameReference asmRef)
                return asmRef.FullName;

            if (rootType?.Scope is MutableAssemblyNameDefinition asmDef)
                return asmDef.FullName;

            var module = rootType?.Scope as MutableModuleDefinition ?? rootType?.Module;
            if (module != null &&
                !ReferenceEquals(module, _assembly.MainModule) &&
                module.Assembly?.Name != null)
            {
                return module.Assembly.Name.FullName;
            }

            return null;
        }

        private static void WritePrimitiveValue(BlobBuilder builder, object value, MutableTypeReference type)
        {
            if (value == null || type == null)
                return;

            switch (type.FullName)
            {
                case "System.Boolean": builder.WriteBoolean(Convert.ToBoolean(value)); break;
                case "System.Byte": builder.WriteByte(Convert.ToByte(value)); break;
                case "System.SByte": builder.WriteSByte(Convert.ToSByte(value)); break;
                case "System.Int16": builder.WriteInt16(Convert.ToInt16(value)); break;
                case "System.UInt16": builder.WriteUInt16(Convert.ToUInt16(value)); break;
                case "System.Int32": builder.WriteInt32(Convert.ToInt32(value)); break;
                case "System.UInt32": builder.WriteUInt32(Convert.ToUInt32(value)); break;
                case "System.Int64": builder.WriteInt64(Convert.ToInt64(value)); break;
                case "System.UInt64": builder.WriteUInt64(Convert.ToUInt64(value)); break;
                case "System.Single": builder.WriteSingle(Convert.ToSingle(value)); break;
                case "System.Double": builder.WriteDouble(Convert.ToDouble(value)); break;
                case "System.Char": builder.WriteUInt16(Convert.ToUInt16(value)); break;
            }
        }

        private static bool TryWritePrimitiveTypeFromObject(BlobBuilder builder, object value)
        {
            if (value is bool) { builder.WriteByte(0x02); return true; }
            if (value is char) { builder.WriteByte(0x03); return true; }
            if (value is sbyte) { builder.WriteByte(0x04); return true; }
            if (value is byte) { builder.WriteByte(0x05); return true; }
            if (value is short) { builder.WriteByte(0x06); return true; }
            if (value is ushort) { builder.WriteByte(0x07); return true; }
            if (value is int) { builder.WriteByte(0x08); return true; }
            if (value is uint) { builder.WriteByte(0x09); return true; }
            if (value is long) { builder.WriteByte(0x0a); return true; }
            if (value is ulong) { builder.WriteByte(0x0b); return true; }
            if (value is float) { builder.WriteByte(0x0c); return true; }
            if (value is double) { builder.WriteByte(0x0d); return true; }
            if (value is Type || value is MutableTypeReference) { builder.WriteByte(0x50); return true; }
            return false;
        }

        private static bool TryWritePrimitiveValueFromObject(BlobBuilder builder, object value)
        {
            if (value is bool boolValue) { builder.WriteBoolean(boolValue); return true; }
            if (value is char charValue) { builder.WriteUInt16(charValue); return true; }
            if (value is sbyte sbyteValue) { builder.WriteSByte(sbyteValue); return true; }
            if (value is byte byteValue) { builder.WriteByte(byteValue); return true; }
            if (value is short shortValue) { builder.WriteInt16(shortValue); return true; }
            if (value is ushort ushortValue) { builder.WriteUInt16(ushortValue); return true; }
            if (value is int intValue) { builder.WriteInt32(intValue); return true; }
            if (value is uint uintValue) { builder.WriteUInt32(uintValue); return true; }
            if (value is long longValue) { builder.WriteInt64(longValue); return true; }
            if (value is ulong ulongValue) { builder.WriteUInt64(ulongValue); return true; }
            if (value is float floatValue) { builder.WriteSingle(floatValue); return true; }
            if (value is double doubleValue) { builder.WriteDouble(doubleValue); return true; }
            return false;
        }

        private BlobBuilder EncodeFieldSignature(MutableTypeReference fieldType)
        {
            var builder = new BlobBuilder();
            var encoder = new BlobEncoder(builder);
            EncodeTypeToBuilder(encoder.FieldSignature(), fieldType);
            return builder;
        }

        private BlobBuilder EncodeMethodSignature(MutableMethodDefinition method)
        {
            return EncodeMethodSignature(
                GetCallingConvention(method),
                !method.IsStatic,
                false,
                method.GenericParameters.Count,
                method.ReturnType,
                method.Parameters.Select(p => p.ParameterType).ToList(),
                -1);
        }

        private static SignatureCallingConvention GetCallingConvention(MutableMethodReference method) =>
            method.CallingConvention == MutableCallingConvention.VarArg
                ? SignatureCallingConvention.VarArgs
                : SignatureCallingConvention.Default;

        private BlobBuilder EncodeCallSite(MutableCallSite callSite)
        {
            return EncodeMethodSignature(
                callSite.CallingConvention,
                callSite.HasThis,
                callSite.ExplicitThis,
                0,
                callSite.ReturnType,
                callSite.ParameterTypes,
                callSite.SentinelIndex);
        }

        private BlobBuilder EncodeMethodSignature(
            SignatureCallingConvention convention,
            bool hasThis,
            bool explicitThis,
            int genericParameterCount,
            MutableTypeReference returnType,
            IReadOnlyList<MutableTypeReference> parameterTypes,
            int sentinelIndex)
        {
            var header = (byte)convention;
            if (genericParameterCount > 0) header |= (byte)SignatureAttributes.Generic;
            if (hasThis) header |= (byte)SignatureAttributes.Instance;
            if (explicitThis) header |= (byte)SignatureAttributes.ExplicitThis;

            var builder = new BlobBuilder();
            builder.WriteByte(header);
            if (genericParameterCount > 0)
                builder.WriteCompressedInteger(genericParameterCount);
            builder.WriteCompressedInteger(parameterTypes.Count);

            var encoder = new SignatureTypeEncoder(builder);
            if (returnType == null)
                builder.WriteByte((byte)SignatureTypeCode.Void);
            else
                EncodeTypeToBuilder(encoder, returnType);

            for (int i = 0; i < parameterTypes.Count; i++)
            {
                if (i == sentinelIndex)
                    builder.WriteByte((byte)SignatureTypeCode.Sentinel);
                EncodeTypeToBuilder(encoder, parameterTypes[i]);
            }

            return builder;
        }

        private void EncodeReturnType(ReturnTypeEncoder encoder, MutableTypeReference type)
        {
            // Handle modified types (modreq/modopt) on return type (e.g., init-only setters)
            if (type is MutableModifiedType modifiedType)
            {
                var modifierHandle = GetTypeHandle(modifiedType.Modifier);
                var modifiersEncoder = encoder.CustomModifiers();
                modifiersEncoder.AddModifier(modifierHandle, isOptional: !modifiedType.IsRequired);
                
                // Now encode the underlying type
                if (modifiedType.ElementType == null || modifiedType.ElementType.FullName == "System.Void")
                {
                    encoder.Void();
                }
                else
                {
                    EncodeTypeToBuilder(encoder.Type(), modifiedType.ElementType);
                }
            }
            else if (type == null || type.FullName == "System.Void")
            {
                encoder.Void();
            }
            else
            {
                EncodeTypeToBuilder(encoder.Type(), type);
            }
        }

        private BlobBuilder EncodePropertySignature(MutablePropertyDefinition prop)
        {
            var builder = new BlobBuilder();
            var encoder = new BlobEncoder(builder);
            var parameterCount = prop.Parameters.Count;
            
            encoder.PropertySignature(!prop.GetMethod?.IsStatic ?? true)
                .Parameters(parameterCount,
                    returnType => EncodeReturnType(returnType, prop.PropertyType),
                    parameters =>
                    {
                        for (int i = 0; i < parameterCount; i++)
                        {
                            var parameter = prop.Parameters[i];
                            EncodeTypeToBuilder(parameters.AddParameter().Type(), parameter.ParameterType);
                        }
                    });
            
            return builder;
        }

        private void EncodeTypeToBuilder(SignatureTypeEncoder encoder, MutableTypeReference type)
        {
            if (type == null)
            {
                encoder.Object();
                return;
            }

            if (type is MutableGenericInstanceType genericInstance)
            {
                EncodeGenericInstance(encoder, genericInstance);
                return;
            }
            
            if (type is MutableArrayType arrayType)
            {
                EncodeArrayType(encoder, arrayType);
                return;
            }
            
            if (type is MutableByReferenceType byRefType)
            {
                EncodeByReferenceType(encoder, byRefType);
                return;
            }
            
            if (type is MutablePointerType pointerType)
            {
                EncodePointerType(encoder, pointerType);
                return;
            }

            if (type is MutableModifiedType modifiedType)
            {
                EncodeModifiedType(encoder, modifiedType);
                return;
            }

            if (type is MutablePinnedType pinnedType)
            {
                encoder.Builder.WriteByte((byte)SignatureTypeCode.Pinned);
                EncodeTypeToBuilder(encoder, pinnedType.ElementType);
                return;
            }
            
            if (type is MutableGenericParameter gp)
            {
                EncodeGenericParameter(encoder, gp);
                return;
            }

            if (type is MutableFunctionPointerType functionPointer)
            {
                encoder.Builder.WriteByte((byte)SignatureTypeCode.FunctionPointer);
                EncodeCallSite(functionPointer.Signature).WriteContentTo(encoder.Builder);
                return;
            }

            if (TryEncodePrimitiveType(encoder, type.FullName))
                return;

            EncodeTypeReference(encoder, type);
        }

        private static bool TryEncodePrimitiveType(SignatureTypeEncoder encoder, string fullName)
        {
            switch (fullName)
            {
                case "System.Void":
                    // Void should not appear in type signatures except return type
                    encoder.Builder.WriteByte((byte)SignatureTypeCode.Void);
                    return true;
                case "System.Boolean": encoder.Boolean(); return true;
                case "System.Char": encoder.Char(); return true;
                case "System.SByte": encoder.SByte(); return true;
                case "System.Byte": encoder.Byte(); return true;
                case "System.Int16": encoder.Int16(); return true;
                case "System.UInt16": encoder.UInt16(); return true;
                case "System.Int32": encoder.Int32(); return true;
                case "System.UInt32": encoder.UInt32(); return true;
                case "System.Int64": encoder.Int64(); return true;
                case "System.UInt64": encoder.UInt64(); return true;
                case "System.Single": encoder.Single(); return true;
                case "System.Double": encoder.Double(); return true;
                case "System.IntPtr": encoder.IntPtr(); return true;
                case "System.UIntPtr": encoder.UIntPtr(); return true;
                case "System.String": encoder.String(); return true;
                case "System.Object": encoder.Object(); return true;
                case "System.TypedReference": encoder.Builder.WriteByte((byte)SignatureTypeCode.TypedReference); return true;
                default: return false;
            }
        }

        private void EncodeGenericInstance(SignatureTypeEncoder encoder, MutableGenericInstanceType genericInstance)
        {
            var elementHandle = GetTypeHandle(genericInstance.ElementType);
            var argsEncoder = encoder.GenericInstantiation(
                elementHandle,
                genericInstance.GenericArguments.Count,
                genericInstance.IsValueType);
            foreach (var arg in genericInstance.GenericArguments)
            {
                EncodeTypeToBuilder(argsEncoder.AddArgument(), arg);
            }
        }

        private void EncodeArrayType(SignatureTypeEncoder encoder, MutableArrayType arrayType)
        {
            if (arrayType.Rank == 1 && !arrayType.HasShape)
            {
                EncodeTypeToBuilder(encoder.SZArray(), arrayType.ElementType);
                return;
            }

            encoder.Array(
                e => EncodeTypeToBuilder(e, arrayType.ElementType),
                s => s.Shape(arrayType.Rank, System.Collections.Immutable.ImmutableArray.CreateRange(arrayType.Sizes),
                    System.Collections.Immutable.ImmutableArray.CreateRange(arrayType.LowerBounds)));
        }

        private void EncodeByReferenceType(SignatureTypeEncoder encoder, MutableByReferenceType byRefType)
        {
            encoder.Builder.WriteByte((byte)SignatureTypeCode.ByReference);
            EncodeTypeToBuilder(encoder, byRefType.ElementType);
        }

        private void EncodePointerType(SignatureTypeEncoder encoder, MutablePointerType pointerType)
        {
            EncodeTypeToBuilder(encoder.Pointer(), pointerType.ElementType);
        }

        private void EncodeModifiedType(SignatureTypeEncoder encoder, MutableModifiedType modifiedType)
        {
            // Get the handle for the modifier type
            var modifierHandle = GetTypeHandle(modifiedType.Modifier);
            
            // Write the custom modifier directly to the blob
            // modreq = 0x1F (ELEMENT_TYPE_CMOD_REQD), modopt = 0x20 (ELEMENT_TYPE_CMOD_OPT)
            if (modifiedType.IsRequired)
            {
                encoder.Builder.WriteByte(0x1F); // ELEMENT_TYPE_CMOD_REQD
            }
            else
            {
                encoder.Builder.WriteByte(0x20); // ELEMENT_TYPE_CMOD_OPT
            }
            
            // Write the modifier type token as a compressed TypeDefOrRefOrSpec coded index
            encoder.Builder.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(modifierHandle));
            
            // Then encode the underlying element type
            EncodeTypeToBuilder(encoder, modifiedType.ElementType);
        }

        private static void EncodeGenericParameter(SignatureTypeEncoder encoder, MutableGenericParameter gp)
        {
            if (gp.IsMethodParameter || gp.Owner is MutableMethodDefinition || gp.Owner is MutableMethodReference)
            {
                encoder.GenericMethodTypeParameter(gp.Position);
            }
            else
            {
                encoder.GenericTypeParameter(gp.Position);
            }
        }

        private void EncodeTypeReference(SignatureTypeEncoder encoder, MutableTypeReference type)
        {
            var handle = GetTypeHandle(type);
            encoder.Type(handle, type.IsValueType);
        }

        private EntityHandle GetTypeHandle(MutableTypeReference type)
        {
            if (type == null)
                return default;

            if (type is MutableTypeDefinition typeDef && _typeDefHandles.TryGetValue(typeDef, out var defHandle))
                return defHandle;

            if (_typeRefHandles.TryGetValue(type, out var existing))
                return existing;

            // Need to create a type reference or type spec
            if (type is MutableGenericParameter || type is MutableGenericInstanceType || type is MutableArrayType ||
                type is MutableByReferenceType || type is MutablePointerType || type is MutableFunctionPointerType ||
                type is MutableModifiedType)
            {
                var sig = new BlobBuilder();
                var sigEncoder = new BlobEncoder(sig);
                EncodeTypeToBuilder(sigEncoder.TypeSpecificationSignature(), type);

                var blob = _metadata.GetOrAddBlob(sig);
                if (!_typeSpecRows.TryGetValue(blob, out var specHandle))
                {
                    specHandle = _metadata.AddTypeSpecification(blob);
                    _typeSpecRows[blob] = specHandle;
                }

                _typeRefHandles[type] = specHandle;
                return specHandle;
            }

            // Create TypeRef
            EntityHandle resolutionScope = GetResolutionScopeHandle(type);
            var typeNamespace = type.Namespace ?? string.Empty;
            if (type.DeclaringType != null)
            {
                // Nested type references are scoped by declaring type, not namespace.
                resolutionScope = GetTypeHandle(type.DeclaringType);
                typeNamespace = string.Empty;
            }

            // A reference to a type of this module uses its definition.
            var isLocal = type.DeclaringType != null
                ? resolutionScope.Kind == HandleKind.TypeDefinition
                : type.Scope == null
                    ? ReferenceEquals(type.Module, _assembly.MainModule)
                    : ReferenceEquals(type.Scope, _assembly.MainModule);
            if (isLocal)
            {
                var declaring = type.DeclaringType != null ? resolutionScope : default;
                if (_localTypes.TryGetValue((declaring, typeNamespace, type.Name), out var localHandle))
                {
                    _typeRefHandles[type] = localHandle;
                    return localHandle;
                }
            }

            var key = (resolutionScope, _metadata.GetOrAddString(typeNamespace), _metadata.GetOrAddString(type.Name));
            if (!_typeRefRows.TryGetValue(key, out var refHandle))
            {
                refHandle = _metadata.AddTypeReference(key.Item1, key.Item2, key.Item3);
                _typeRefRows[key] = refHandle;
            }

            _typeRefHandles[type] = refHandle;
            return refHandle;
        }

        private StandaloneSignatureHandle AddStandaloneSignature(BlobBuilder signature)
        {
            var blob = _metadata.GetOrAddBlob(signature);
            if (!_standaloneRows.TryGetValue(blob, out var handle))
            {
                handle = _metadata.AddStandaloneSignature(blob);
                _standaloneRows[blob] = handle;
            }

            return handle;
        }

        private MemberReferenceHandle AddMemberReference(EntityHandle parent, string name, BlobBuilder signature)
        {
            var key = (parent, _metadata.GetOrAddString(name), _metadata.GetOrAddBlob(signature));
            if (!_memberRefRows.TryGetValue(key, out var handle))
            {
                handle = _metadata.AddMemberReference(key.Item1, key.Item2, key.Item3);
                _memberRefRows[key] = handle;
            }

            return handle;
        }

        private void WriteSecurityDeclarations()
        {
            if (!_assemblyDefHandle.IsNil)
                WriteSecurityDeclarations(_assemblyDefHandle, _assembly.SecurityDeclarations);

            foreach (var type in _orderedTypes)
            {
                WriteSecurityDeclarations(_typeDefHandles[type], type.SecurityDeclarations);
                foreach (var method in type.Methods)
                {
                    if (_methodDefHandles.TryGetValue(method, out var methodHandle))
                        WriteSecurityDeclarations(methodHandle, method.SecurityDeclarations);
                }
            }
        }

        private void WriteSecurityDeclarations(EntityHandle parent, IEnumerable<MutableSecurityDeclaration> declarations)
        {
            foreach (var declaration in declarations)
            {
                if (declaration.PermissionSet == null)
                    continue;

                _metadata.AddDeclarativeSecurityAttribute(
                    parent,
                    (DeclarativeSecurityAction)declaration.Action,
                    _metadata.GetOrAddBlob(declaration.PermissionSet));
            }
        }

        private void WriteExportedTypes()
        {
            var handles = new Dictionary<MutableExportedType, ExportedTypeHandle>();
            foreach (var exported in _assembly.MainModule.ExportedTypes)
            {
                WriteExportedType(exported, handles);
            }
        }

        private ExportedTypeHandle WriteExportedType(MutableExportedType exported, Dictionary<MutableExportedType, ExportedTypeHandle> handles)
        {
            if (handles.TryGetValue(exported, out var existing))
                return existing;

            EntityHandle implementation = default;
            if (exported.Scope is MutableExportedType parent)
            {
                var parentHandle = WriteExportedType(parent, handles);
                if (!parentHandle.IsNil)
                    implementation = parentHandle;
            }
            else if (exported.Scope is MutableAssemblyNameReference assembly &&
                     TryGetOrAddAssemblyReference(assembly.Name, assembly.Version, assembly.Culture, assembly.PublicKeyToken, assembly.Attributes, out var assemblyHandle))
            {
                implementation = assemblyHandle;
            }

            if (implementation.IsNil)
                return default;

            var handle = _metadata.AddExportedType(
                exported.Attributes,
                string.IsNullOrEmpty(exported.Namespace) ? default : _metadata.GetOrAddString(exported.Namespace),
                _metadata.GetOrAddString(exported.Name),
                implementation,
                exported.TypeDefinitionId);
            handles[exported] = handle;
            return handle;
        }

        private EntityHandle GetResolutionScopeHandle(MutableTypeReference type)
        {
            if (type?.Scope is MutableAssemblyNameReference asmRef &&
                TryGetOrAddAssemblyReference(asmRef.Name, asmRef.Version, asmRef.Culture, asmRef.PublicKeyToken, asmRef.Attributes, out var asmHandle))
            {
                return asmHandle;
            }

            if (type?.Scope is MutableAssemblyNameDefinition asmDef &&
                TryGetOrAddAssemblyReference(asmDef.Name, asmDef.Version, asmDef.Culture, asmDef.PublicKeyToken, asmDef.Attributes, out var asmDefHandle))
            {
                return asmDefHandle;
            }

            if (type?.Scope is MutableModuleDefinition scopeModule)
            {
                if (ReferenceEquals(scopeModule, _assembly.MainModule))
                    return _moduleDefHandle;

                if (scopeModule.Assembly?.Name != null &&
                    TryGetOrAddAssemblyReference(
                        scopeModule.Assembly.Name.Name,
                        scopeModule.Assembly.Name.Version,
                        scopeModule.Assembly.Name.Culture,
                        scopeModule.Assembly.Name.PublicKeyToken,
                        scopeModule.Assembly.Name.Attributes,
                        out var scopeAsmHandle))
                {
                    return scopeAsmHandle;
                }
            }

            if (type?.Module != null)
            {
                if (ReferenceEquals(type.Module, _assembly.MainModule))
                    return _moduleDefHandle;

                if (type.Module.Assembly?.Name != null &&
                    TryGetOrAddAssemblyReference(
                        type.Module.Assembly.Name.Name,
                        type.Module.Assembly.Name.Version,
                        type.Module.Assembly.Name.Culture,
                        type.Module.Assembly.Name.PublicKeyToken,
                        type.Module.Assembly.Name.Attributes,
                        out var moduleAsmHandle))
                {
                    return moduleAsmHandle;
                }
            }

            return default;
        }

        private bool TryGetOrAddAssemblyReference(
            string name,
            Version version,
            string culture,
            byte[] publicKeyToken,
            AssemblyNameFlags attributes,
            out AssemblyReferenceHandle handle)
        {
            foreach (var pair in _asmRefHandles)
            {
                var existing = pair.Key;
                if (!string.Equals(existing.Name, name, StringComparison.Ordinal))
                    continue;
                if (!Equals(existing.Version, version))
                    continue;
                if (!string.Equals(existing.Culture ?? string.Empty, culture ?? string.Empty, StringComparison.Ordinal))
                    continue;
                if (existing.Attributes != attributes)
                    continue;
                if (!ByteArraysEqual(existing.PublicKeyToken, publicKeyToken))
                    continue;

                handle = pair.Value;
                return true;
            }

            if (string.IsNullOrEmpty(name))
            {
                handle = default;
                return false;
            }

            var added = _metadata.AddAssemblyReference(
                _metadata.GetOrAddString(name),
                version,
                _metadata.GetOrAddString(culture ?? string.Empty),
                publicKeyToken != null && publicKeyToken.Length > 0
                    ? _metadata.GetOrAddBlob(publicKeyToken)
                    : default,
                (AssemblyFlags)attributes,
                default);

            var synthetic = new MutableAssemblyNameReference(name, version)
            {
                Culture = culture,
                PublicKeyToken = publicKeyToken,
                Attributes = attributes
            };
            _asmRefHandles[synthetic] = added;
            handle = added;
            return true;
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }

            return true;
        }

        private EntityHandle GetMethodHandle(MutableMethodReference method)
        {
            if (method == null)
                return default;

            if (method is MutableGenericInstanceMethod genericInstance)
            {
                if (_methodRefHandles.TryGetValue(method, out var existingSpec))
                    return existingSpec;

                var elementHandle = GetMethodHandle(genericInstance.ElementMethod);
                var specSig = new BlobBuilder();
                var specEncoder = new BlobEncoder(specSig);
                var argsEncoder = specEncoder.MethodSpecificationSignature(genericInstance.GenericArguments.Count);
                foreach (var arg in genericInstance.GenericArguments)
                {
                    EncodeTypeToBuilder(argsEncoder.AddArgument(), arg);
                }

                var specKey = (elementHandle, _metadata.GetOrAddBlob(specSig));
                if (!_methodSpecRows.TryGetValue(specKey, out var specHandle))
                {
                    specHandle = _metadata.AddMethodSpecification(specKey.Item1, specKey.Item2);
                    _methodSpecRows[specKey] = specHandle;
                }

                _methodRefHandles[method] = specHandle;
                return specHandle;
            }

            if (method is MutableMethodDefinition methodDef && _methodDefHandles.TryGetValue(methodDef, out var defHandle))
                return defHandle;

            if (TryResolveMethodReferenceToDefinitionHandle(method, out var resolvedDefHandle))
                return resolvedDefHandle;

            if (_methodRefHandles.TryGetValue(method, out var existing))
                return existing;

            // Create MemberRef
            EntityHandle declaringHandle;
            var name = method.Name;
            if (method.VarArgDefinition != null && _methodDefHandles.TryGetValue(method.VarArgDefinition, out var calledHandle))
            {
                declaringHandle = calledHandle;
                name = method.VarArgDefinition.Name;
            }
            else
            {
                declaringHandle = GetTypeHandle(method.DeclaringType);
            }

            var refHandle = AddMemberReference(declaringHandle, name, EncodeMethodReferenceSignature(method));
            _methodRefHandles[method] = refHandle;
            return refHandle;
        }

        private bool TryResolveMethodReferenceToDefinitionHandle(
            MutableMethodReference methodReference,
            out EntityHandle methodDefinitionHandle)
        {
            methodDefinitionHandle = default;
            if (methodReference == null)
                return false;

            if (methodReference.DeclaringType is MutableGenericInstanceType)
                return false;

            // A vararg call needs its own signature, so it stays a member reference.
            if (methodReference.VarArgDefinition != null || methodReference.SentinelIndex >= 0)
                return false;

            MutableTypeDefinition declaringTypeDefinition = ResolveDeclaringTypeDefinition(methodReference.DeclaringType);
            if (declaringTypeDefinition == null)
                return false;

            foreach (var candidate in declaringTypeDefinition.Methods)
            {
                if (!string.Equals(candidate.Name, methodReference.Name, StringComparison.Ordinal))
                    continue;

                if (candidate.GenericParameters.Count != methodReference.GenericParameters.Count)
                    continue;

                if (candidate.Parameters.Count != methodReference.Parameters.Count)
                    continue;

                if (GetCallingConvention(candidate) != GetCallingConvention(methodReference))
                    continue;

                if (!AreEquivalentTypes(candidate.ReturnType, methodReference.ReturnType))
                    continue;

                bool parametersMatch = true;
                for (int i = 0; i < candidate.Parameters.Count; i++)
                {
                    if (!AreEquivalentTypes(candidate.Parameters[i].ParameterType, methodReference.Parameters[i].ParameterType))
                    {
                        parametersMatch = false;
                        break;
                    }
                }

                if (!parametersMatch)
                    continue;

                if (_methodDefHandles.TryGetValue(candidate, out var handle))
                {
                    methodDefinitionHandle = handle;
                    return true;
                }
            }

            return false;
        }

        private MutableTypeDefinition ResolveDeclaringTypeDefinition(MutableTypeReference declaringType)
        {
            if (declaringType == null)
                return null;

            if (declaringType is MutableTypeDefinition typeDefinition)
                return typeDefinition;

            if (declaringType is MutableGenericInstanceType genericInstance)
                return ResolveDeclaringTypeDefinition(genericInstance.ElementType);

            return declaringType.Resolve();
        }

        private static bool AreEquivalentTypes(MutableTypeReference left, MutableTypeReference right)
        {
            if (ReferenceEquals(left, right))
                return true;

            if (left == null || right == null)
                return false;

            if (left is MutableGenericParameter leftGenericParameter &&
                right is MutableGenericParameter rightGenericParameter)
            {
                bool leftMethodOwned = leftGenericParameter.Owner is MutableMethodReference || leftGenericParameter.Owner is MutableMethodDefinition;
                bool rightMethodOwned = rightGenericParameter.Owner is MutableMethodReference || rightGenericParameter.Owner is MutableMethodDefinition;
                return leftMethodOwned == rightMethodOwned && leftGenericParameter.Position == rightGenericParameter.Position;
            }

            if (left is MutableGenericInstanceType leftGenericInstance &&
                right is MutableGenericInstanceType rightGenericInstance)
            {
                if (!AreEquivalentTypes(leftGenericInstance.ElementType, rightGenericInstance.ElementType))
                    return false;

                if (leftGenericInstance.GenericArguments.Count != rightGenericInstance.GenericArguments.Count)
                    return false;

                for (int i = 0; i < leftGenericInstance.GenericArguments.Count; i++)
                {
                    if (!AreEquivalentTypes(leftGenericInstance.GenericArguments[i], rightGenericInstance.GenericArguments[i]))
                        return false;
                }

                return true;
            }

            if (left is MutableArrayType leftArray && right is MutableArrayType rightArray)
                return leftArray.Rank == rightArray.Rank && AreEquivalentTypes(leftArray.ElementType, rightArray.ElementType);

            if (left is MutableByReferenceType leftByRef && right is MutableByReferenceType rightByRef)
                return AreEquivalentTypes(leftByRef.ElementType, rightByRef.ElementType);

            if (left is MutablePointerType leftPointer && right is MutablePointerType rightPointer)
                return AreEquivalentTypes(leftPointer.ElementType, rightPointer.ElementType);

            if (left is MutableModifiedType leftModified && right is MutableModifiedType rightModified)
            {
                return leftModified.IsRequired == rightModified.IsRequired &&
                       AreEquivalentTypes(leftModified.Modifier, rightModified.Modifier) &&
                       AreEquivalentTypes(leftModified.ElementType, rightModified.ElementType);
            }

            if (left is MutablePinnedType leftPinned && right is MutablePinnedType rightPinned)
                return AreEquivalentTypes(leftPinned.ElementType, rightPinned.ElementType);

            if (left is MutableFunctionPointerType leftFunction && right is MutableFunctionPointerType rightFunction)
            {
                var a = leftFunction.Signature;
                var b = rightFunction.Signature;
                return a.CallingConvention == b.CallingConvention &&
                       a.ParameterTypes.Count == b.ParameterTypes.Count &&
                       AreEquivalentTypes(a.ReturnType, b.ReturnType) &&
                       a.ParameterTypes.Zip(b.ParameterTypes, AreEquivalentTypes).All(equal => equal);
            }

            return string.Equals(left.FullName, right.FullName, StringComparison.Ordinal);
        }

        private EntityHandle GetFieldHandle(MutableFieldReference field)
        {
            if (field == null)
                return default;

            if (TryCreateSelfGenericFieldReference(field, out var selfGenericField))
            {
                field = selfGenericField;
            }

            if (field is MutableFieldDefinition fieldDef && _fieldDefHandles.TryGetValue(fieldDef, out var defHandle))
                return defHandle;

            if (_fieldRefHandles.TryGetValue(field, out var existing))
                return existing;

            // Create MemberRef
            var declaringHandle = GetTypeHandle(field.DeclaringType);
            var refHandle = AddMemberReference(declaringHandle, field.Name, EncodeFieldSignature(field.FieldType));
            
            _fieldRefHandles[field] = refHandle;
            return refHandle;
        }

        private static bool TryCreateSelfGenericFieldReference(
            MutableFieldReference field,
            out MutableFieldReference fieldReference)
        {
            fieldReference = null;

            var declaringTypeDefinition = field?.DeclaringType as MutableTypeDefinition;
            var declaringTypeReference = field?.DeclaringType;
            if (declaringTypeReference == null)
                return false;
            if (declaringTypeReference is MutableGenericInstanceType)
                return false;

            var genericParameterCount = declaringTypeDefinition?.GenericParameters.Count ?? 0;
            if (genericParameterCount == 0)
            {
                var tickIndex = declaringTypeReference.Name?.LastIndexOf('`') ?? -1;
                if (tickIndex < 0 ||
                    tickIndex == declaringTypeReference.Name.Length - 1 ||
                    !int.TryParse(declaringTypeReference.Name.Substring(tickIndex + 1), out genericParameterCount))
                {
                    return false;
                }
            }

            if (genericParameterCount == 0)
                return false;

            var declaringType = new MutableGenericInstanceType(declaringTypeReference, genericParameterCount);
            for (int i = 0; i < genericParameterCount; i++)
            {
                var parameter = declaringTypeDefinition != null && i < declaringTypeDefinition.GenericParameters.Count
                    ? declaringTypeDefinition.GenericParameters[i]
                    : new MutableGenericParameter("T" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), declaringTypeReference)
                    {
                        Position = i
                    };
                declaringType.GenericArguments.Add(parameter);
            }

            fieldReference = new MutableFieldReference(field.Name, field.FieldType, declaringType);
            return true;
        }

        private EntityHandle GetTokenHandle(object operand)
        {
            switch (operand)
            {
                case MutableTypeReference type: return GetTypeHandle(type);
                case MutableMethodReference method: return GetMethodHandle(method);
                case MutableFieldReference field: return GetFieldHandle(field);
                default: return default;
            }
        }

        private BlobBuilder EncodeMethodReferenceSignature(MutableMethodReference method)
        {
            return EncodeMethodSignature(
                GetCallingConvention(method),
                method.HasThis,
                false,
                method.GenericParameters.Count,
                method.ReturnType,
                method.Parameters.Select(p => p.ParameterType).ToList(),
                method.SentinelIndex);
        }

        private EntityHandle GetMethodHandleForImpl(MutableMethodReference method)
        {
            if (method is MutableGenericInstanceMethod genericInstance)
                method = genericInstance.ElementMethod;

            var handle = GetMethodHandle(method);
            if (handle.Kind == HandleKind.MethodSpecification)
                return default;

            return handle;
        }

        private UserStringHandle GetOrAddUserString(string value)
        {
            if (_userStringHandles.TryGetValue(value, out var handle))
                return handle;
            
            handle = _metadata.GetOrAddUserString(value);
            _userStringHandles[value] = handle;
            return handle;
        }

        private void WritePEFile(Stream stream)
        {
            var module = _assembly.MainModule;
            
            var peHeaderBuilder = CreatePEHeaderBuilder(module);

            // Create managed PE builder
            var corFlags = CorFlags.ILOnly;
            if (module.Attributes.HasFlag(MutableModuleAttributes.Required32Bit))
                corFlags |= CorFlags.Requires32Bit;
            if (module.Attributes.HasFlag(MutableModuleAttributes.Preferred32Bit))
                corFlags |= CorFlags.Prefers32Bit;

            // Only set StrongNameSigned if a signing key is provided. If the original
            // module was marked StrongNameSigned but we don't have a key blob, clear
            // the flag to avoid producing an assembly with a missing/invalid
            // strong-name signature which causes runtime load failures.
            var wantsStrongName = module.Attributes.HasFlag(MutableModuleAttributes.StrongNameSigned) || _parameters.StrongNameKeyBlob != null;
            if (wantsStrongName && _parameters.StrongNameKeyBlob == null)
            {
                LeXtudio.Metadata.LoggerService.Logger.LogWarning("MutableAssemblyWriter: assembly marked StrongNameSigned but no key blob provided; writing unsigned assembly and clearing StrongNameSigned flag.");
                wantsStrongName = false;
            }

            // Set StrongNameSigned based on whether we actually want a strong-name
            // signature (wantsStrongName) rather than solely the presence of a
            // key blob. This keeps the flags consistent with the reserved
            // signature directory size below.
            if (wantsStrongName)
            {
                corFlags |= CorFlags.StrongNameSigned;
            }
            else
            {
                corFlags &= ~CorFlags.StrongNameSigned;
            }

            MethodDefinitionHandle entryPoint = default;
            if (module.Kind != MutableModuleKind.Dll)
            {
                var entryPointMethod = module.EntryPoint ?? _assembly.EntryPoint;
                if (entryPointMethod == null)
                {
                    throw new InvalidOperationException(
                        $"Executable module '{module.Name}' does not have an entry point.");
                }

                var entryPointHandle = GetMethodHandle(entryPointMethod);
                if (entryPointHandle.Kind != HandleKind.MethodDefinition)
                {
                    throw new InvalidOperationException(
                        $"Executable module '{module.Name}' entry point '{entryPointMethod.FullName}' did not resolve to a method definition.");
                }

                entryPoint = (MethodDefinitionHandle)entryPointHandle;
            }

            LeXtudio.Metadata.LoggerService.Logger.LogDebug($"MutableAssemblyWriter: module.Attributes={module.Attributes} wantsStrongName={(wantsStrongName ? 1 : 0)} corFlags={corFlags}");
            var strongNameSignatureSize = wantsStrongName && _parameters.StrongNameKeyBlob != null
                ? _parameters.StrongNameKeyBlob.Length
                : 0;

            ResourceSectionBuilder nativeResources = null;
            if (module.OriginalImageBytes != null && module.OriginalImageBytes.Length > 0)
            {
                try
                {
                    using var origPeStream = new MemoryStream(module.OriginalImageBytes);
                    using var origPeReader = new PEReader(origPeStream);
                    var headers = origPeReader.PEHeaders;
                    var resourceDir = headers.PEHeader?.ResourceTableDirectory;
                    if (resourceDir.HasValue && resourceDir.Value.Size > 0 && resourceDir.Value.RelativeVirtualAddress != 0)
                    {
                        // The absolute RVAs stored in each resource leaf IMAGE_RESOURCE_DATA_ENTRY
                        // are relative to the original section base, so capture that base before
                        // the section is relocated. Guessing it from the section bytes is unreliable
                        // because the directory entries, data entries and data blobs are laid out
                        // differently by different toolchains (link.exe/cvtres vs Mono/Xamarin).
                        int originalSectionRva = ResolveSectionRva(headers, resourceDir.Value.RelativeVirtualAddress);
                        if (originalSectionRva != 0)
                        {
                            var sectionData = origPeReader.GetSectionData(resourceDir.Value.RelativeVirtualAddress);
                            var resourceBytes = sectionData.GetReader(0, resourceDir.Value.Size).ReadBytes(resourceDir.Value.Size);
                            nativeResources = new RawWin32ResourceSectionBuilder(resourceBytes, originalSectionRva);
                        }
                    }
                }
                catch
                {
                    // Best-effort: if we can't read native resources, proceed without them.
                }
            }

            DebugDirectoryBuilder debugDirectory = null;
            BlobBuilder pdbBlob = null;
            var embedSymbols = _parameters.EmbedSymbols || (_parameters.SymbolStream == null && _symbolFilePath == null);
            if (_parameters.WriteSymbols)
            {
                var pdbName = _parameters.SymbolFileName
                    ?? (_symbolFilePath != null ? Path.GetFileName(_symbolFilePath) : Path.ChangeExtension(module.Name ?? "module", "pdb"));
                debugDirectory = MutablePdbWriter.Build(
                    _metadata, _methodDefHandles, _debugBodies, entryPoint, pdbName, embedSymbols,
                    _parameters.WriteLocalNames, out pdbBlob);
            }

            var peBuilder = new ManagedPEBuilder(
                peHeaderBuilder,
                new MetadataRootBuilder(_metadata),
                _ilStream,
                mappedFieldData: _mappedFieldData,
                managedResources: _managedResources,
                nativeResources: nativeResources,
                debugDirectoryBuilder: debugDirectory,
                strongNameSignatureSize: strongNameSignatureSize,
                entryPoint: entryPoint,
                flags: corFlags);

            // Write to blob
            var peBlob = new BlobBuilder();
            peBuilder.Serialize(peBlob);

            // Attempt to preserve a small set of original PE header fields (timestamp)
            // to minimize binary churn when performing a rewrite. If the original
            // module file is available via module.FileName, copy the 4-byte
            // COFF TimeDateStamp from the original into the newly generated PE.
            var newBytes = peBlob.ToArray();
            try
            {
                byte[] origBytes = null;

                // Prefer preserved original image bytes populated by the reader.
                if (module.OriginalImageBytes != null && module.OriginalImageBytes.Length > 0)
                {
                    origBytes = module.OriginalImageBytes;
                }
                else if (!string.IsNullOrEmpty(module.FileName) && File.Exists(module.FileName))
                {
                    origBytes = File.ReadAllBytes(module.FileName);
                }

                if (origBytes != null && origBytes.Length >= 0x40 && newBytes.Length >= 0x40)
                {
                    // e_lfanew is at offset 0x3c in DOS header
                    var origPe = BitConverter.ToInt32(origBytes, 0x3c);
                    var newPe = BitConverter.ToInt32(newBytes, 0x3c);
                    // COFF TimeDateStamp is at PE + 8
                    var origTimeStampOffset = origPe + 8;
                    var newTimeStampOffset = newPe + 8;
                    if (origTimeStampOffset + 4 <= origBytes.Length && newTimeStampOffset + 4 <= newBytes.Length)
                    {
                        Buffer.BlockCopy(origBytes, origTimeStampOffset, newBytes, newTimeStampOffset, 4);
                        LeXtudio.Metadata.LoggerService.Logger.LogDebug($"MutableAssemblyWriter: preserved TimeDateStamp from original module: 0x{BitConverter.ToInt32(origBytes, origTimeStampOffset):X8}");
                    }

                    // Optional header copying removed: we now try to set equivalent
                    // PEHeaderBuilder properties earlier so the PE is laid out
                    // deterministically by ManagedPEBuilder.
                }
            }
            catch
            {
                // Be conservative: if anything fails here, fall back to writing the
                // original generated blob unchanged.
                newBytes = peBlob.ToArray();
            }

            // Write to stream
            stream.Write(newBytes, 0, newBytes.Length);

            if (pdbBlob != null && !embedSymbols)
            {
                if (_parameters.SymbolStream != null)
                {
                    pdbBlob.WriteContentTo(_parameters.SymbolStream);
                }
                else if (_symbolFilePath != null)
                {
                    using var pdbFile = new FileStream(_symbolFilePath, FileMode.Create, FileAccess.Write);
                    pdbBlob.WriteContentTo(pdbFile);
                }
            }
        }

        private static PEHeaderBuilder CreatePEHeaderBuilder(MutableModuleDefinition module)
        {
            var subsystem = module.Kind == MutableModuleKind.Windows ? Subsystem.WindowsGui : Subsystem.WindowsCui;
            var kindCharacteristics = Characteristics.ExecutableImage |
                                      (module.Kind == MutableModuleKind.Dll ? Characteristics.Dll : 0);

            if (module.OriginalImageBytes != null && module.OriginalImageBytes.Length >= 0x40)
            {
                using var reader = new PEReader(new MemoryStream(module.OriginalImageBytes));
                var headers = reader.PEHeaders;
                var original = headers.PEHeader;

                // A precompiled (ReadyToRun) or mixed image is written out as IL only, so its
                // machine and flags no longer apply.
                if (original != null && headers.CorHeader != null && (headers.CorHeader.Flags & CorFlags.ILOnly) != 0)
                {
                    return new PEHeaderBuilder(
                        machine: headers.CoffHeader.Machine,
                        sectionAlignment: original.SectionAlignment,
                        fileAlignment: original.FileAlignment,
                        imageBase: original.ImageBase,
                        majorLinkerVersion: original.MajorLinkerVersion,
                        minorLinkerVersion: original.MinorLinkerVersion,
                        majorOperatingSystemVersion: original.MajorOperatingSystemVersion,
                        minorOperatingSystemVersion: original.MinorOperatingSystemVersion,
                        majorImageVersion: original.MajorImageVersion,
                        minorImageVersion: original.MinorImageVersion,
                        majorSubsystemVersion: original.MajorSubsystemVersion,
                        minorSubsystemVersion: original.MinorSubsystemVersion,
                        subsystem: module.Kind == MutableModuleKind.Dll ? original.Subsystem : subsystem,
                        dllCharacteristics: original.DllCharacteristics,
                        imageCharacteristics: (headers.CoffHeader.Characteristics & ~Characteristics.Dll) | kindCharacteristics,
                        sizeOfStackReserve: original.SizeOfStackReserve,
                        sizeOfStackCommit: original.SizeOfStackCommit,
                        sizeOfHeapReserve: original.SizeOfHeapReserve,
                        sizeOfHeapCommit: original.SizeOfHeapCommit);
                }
            }

            return new PEHeaderBuilder(imageCharacteristics: kindCharacteristics, subsystem: subsystem);
        }

        private void WriteResources()
        {
            var module = _assembly.MainModule;
            if (module.Resources == null || module.Resources.Count == 0)
                return;

            foreach (var res in module.Resources)
            {
                if (res is MutableAssemblyLinkedResource linked)
                {
                    var target = linked.Assembly;
                    if (target != null &&
                        TryGetOrAddAssemblyReference(target.Name, target.Version, target.Culture, target.PublicKeyToken, target.Attributes, out var linkedHandle))
                    {
                        _metadata.AddManifestResource(
                            (ManifestResourceAttributes)linked.Attributes,
                            _metadata.GetOrAddString(linked.Name ?? string.Empty),
                            linkedHandle,
                            0);
                    }

                    continue;
                }

                if (res.ResourceType != MutableResourceType.Embedded)
                    continue;

                var embed = (MutableEmbeddedResource)res;
                var data = embed.GetResourceData() ?? Array.Empty<byte>();
                uint offset = checked((uint)_managedResources.Count);

                _managedResources.WriteInt32(data.Length);
                _managedResources.WriteBytes(data);

                var nameHandle = _metadata.GetOrAddString(embed.Name ?? string.Empty);
                _metadata.AddManifestResource((ManifestResourceAttributes)embed.Attributes, nameHandle, default(EntityHandle), offset);
            }
        }

        private static int GetExceptionBoundaryOffset(MutableMethodBody body, MutableInstruction instruction, int defaultOffset)
        {
            if (instruction == null)
                return defaultOffset;

            foreach (var candidate in body.Instructions)
            {
                if (ReferenceEquals(candidate, instruction))
                    return candidate.Offset;
            }

            return defaultOffset;
        }

        private static bool HasSmallExceptionRegions(MutableMethodBody body, int codeSize)
        {
            if (body.ExceptionHandlers == null || body.ExceptionHandlers.Count == 0)
                return true;

            foreach (var eh in body.ExceptionHandlers)
            {
                int tryStart = GetExceptionBoundaryOffset(body, eh.TryStart, 0);
                int tryEnd = GetExceptionBoundaryOffset(body, eh.TryEnd, codeSize);
                int handlerStart = GetExceptionBoundaryOffset(body, eh.HandlerStart, 0);
                int handlerEnd = GetExceptionBoundaryOffset(body, eh.HandlerEnd, codeSize);
                int filterStart = GetExceptionBoundaryOffset(body, eh.FilterStart, handlerStart);

                int tryLength = tryEnd - tryStart;
                int handlerLength = handlerEnd - handlerStart;

                if (tryStart < 0 || handlerStart < 0 || filterStart < 0)
                    return false;

                if (tryStart > ushort.MaxValue || handlerStart > ushort.MaxValue || filterStart > ushort.MaxValue)
                    return false;

                if (tryLength < 0 || handlerLength < 0 || tryLength > byte.MaxValue || handlerLength > byte.MaxValue)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Returns the virtual address (section base) of the PE section that contains
        /// <paramref name="rva"/>, or 0 when no section matches.
        /// </summary>
        internal static int ResolveSectionRva(PEHeaders headers, int rva)
        {
            if (headers == null)
                return 0;

            foreach (var section in headers.SectionHeaders)
            {
                int size = Math.Max(section.VirtualSize, section.SizeOfRawData);
                if (rva >= section.VirtualAddress && rva < section.VirtualAddress + size)
                    return section.VirtualAddress;
            }

            return 0;
        }
    }

    /// <summary>
    /// Serializes a raw Win32 resource section copied from the original PE, adjusting
    /// leaf data entry RVAs to account for the new section's virtual address.
    /// </summary>
    internal sealed class RawWin32ResourceSectionBuilder : ResourceSectionBuilder
    {
        private readonly byte[] _originalSectionBytes;
        private readonly int _originalSectionRva;

        public RawWin32ResourceSectionBuilder(byte[] originalSectionBytes, int originalSectionRva)
        {
            _originalSectionBytes = originalSectionBytes ?? throw new ArgumentNullException(nameof(originalSectionBytes));
            _originalSectionRva = originalSectionRva;
        }

        protected override void Serialize(BlobBuilder builder, SectionLocation location)
        {
            // The Win32 resource directory tree uses absolute RVAs in IMAGE_RESOURCE_DATA_ENTRY
            // records (the leaf nodes). When we move the .rsrc section to a new virtual address,
            // we must patch every leaf OffsetToData field so it points to the correct new RVA.
            //
            // Directory entries that point to sub-directories use offsets relative to the start of
            // the resource directory (bit 31 set), so those do NOT need patching.
            //
            // Because the whole section is relocated by a constant delta
            // (newSectionRva - originalSectionRva), every absolute RVA stored inside the
            // section simply shifts by that delta — regardless of how the toolchain that
            // produced the section interleaved directory entries, data entries and data blobs.

            var bytes = (byte[])_originalSectionBytes.Clone();
            try
            {
                PatchResourceDataEntries(bytes, _originalSectionRva, location.RelativeVirtualAddress);
            }
            catch
            {
                // If patching fails for any reason, write the unpatched bytes.
                // The resources will exist but data pointers may be wrong; this is
                // still better than dropping resources entirely.
            }

            builder.WriteBytes(bytes);
        }

        /// <summary>
        /// Rewrites every leaf <c>IMAGE_RESOURCE_DATA_ENTRY.OffsetToData</c> (an absolute RVA)
        /// by adding the section relocation delta.
        /// </summary>
        /// <param name="bytes">Raw <c>.rsrc</c> section bytes (root resource directory at offset 0).</param>
        /// <param name="originalSectionRva">Virtual address of the original <c>.rsrc</c> section.</param>
        /// <param name="newSectionRva">Virtual address of the relocated <c>.rsrc</c> section.</param>
        internal static void PatchResourceDataEntries(byte[] bytes, int originalSectionRva, int newSectionRva)
        {
            if (bytes == null || bytes.Length < 16 || originalSectionRva <= 0)
                return;

            int delta = newSectionRva - originalSectionRva;
            if (delta == 0)
                return;

            // Collect every leaf IMAGE_RESOURCE_DATA_ENTRY offset (offsets are relative to the
            // start of the resource directory) and shift the absolute RVA stored in each.
            var leafOffsets = new List<int>();
            CollectLeafOffsets(bytes, 0, leafOffsets, depth: 0);

            foreach (int off in leafOffsets)
            {
                if (off < 0 || off + 4 > bytes.Length)
                    continue;

                int oldRva = BitConverter.ToInt32(bytes, off);
                if (oldRva <= 0)
                    continue;

                int newRva = oldRva + delta;
                bytes[off] = (byte)newRva;
                bytes[off + 1] = (byte)(newRva >> 8);
                bytes[off + 2] = (byte)(newRva >> 16);
                bytes[off + 3] = (byte)(newRva >> 24);
            }
        }

        // IMAGE_RESOURCE_DIRECTORY is 16 bytes header + 8 bytes per entry
        // IMAGE_RESOURCE_DIRECTORY_ENTRY: DWORD Name/Id, DWORD OffsetToDataOrDirectory
        private static void CollectLeafOffsets(byte[] bytes, int dirOffset, List<int> leafOffsets, int depth)
        {
            if (depth > 3 || dirOffset < 0 || dirOffset + 16 > bytes.Length)
                return;

            // Skip 16-byte IMAGE_RESOURCE_DIRECTORY header
            int namedCount = BitConverter.ToUInt16(bytes, dirOffset + 12);
            int idCount = BitConverter.ToUInt16(bytes, dirOffset + 14);
            int totalEntries = namedCount + idCount;

            int entryOffset = dirOffset + 16;
            for (int i = 0; i < totalEntries; i++)
            {
                int entryStart = entryOffset + i * 8;
                if (entryStart + 8 > bytes.Length)
                    break;

                uint offsetToDataOrDir = BitConverter.ToUInt32(bytes, entryStart + 4);
                bool isDirectory = (offsetToDataOrDir & 0x80000000u) != 0;

                if (isDirectory)
                {
                    int subDirOffset = (int)(offsetToDataOrDir & 0x7FFFFFFFu);
                    CollectLeafOffsets(bytes, subDirOffset, leafOffsets, depth + 1);
                }
                else
                {
                    // This is an offset to an IMAGE_RESOURCE_DATA_ENTRY within the section
                    leafOffsets.Add((int)offsetToDataOrDir);
                }
            }
        }
    }
}
