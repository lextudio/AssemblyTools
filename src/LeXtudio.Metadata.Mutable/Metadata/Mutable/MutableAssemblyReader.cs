using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Reads assemblies into the mutable object model using System.Reflection.Metadata.
    /// This replaces the need for legacy Mono.Cecil.AssemblyDefinition.ReadAssembly().
    /// </summary>
    public class MutableAssemblyReader : IDisposable
    {
        private byte[] _originalImageBytes;
        private PEReader _peReader;
        private MetadataReader _metadataReader;
        private MutableModuleDefinition _module;
        private MutableAssemblyDefinition _assembly;
        private string _fileName;
        private bool _readMethodBodies = true;
        private int _entryPointToken;

        // Portable PDB state (only populated when ReadSymbols is requested and a PDB is found).
        private MetadataReaderProvider _pdbProvider;
        private MetadataReader _pdbReader;
        private Dictionary<DocumentHandle, MutableDocument> _documentCache;
        private NativePdbReader _nativePdb;

        // Handle caches
        private Dictionary<TypeDefinitionHandle, MutableTypeDefinition> _typeDefCache;
        private Dictionary<MethodDefinitionHandle, MutableMethodDefinition> _methodDefCache;
        private Dictionary<FieldDefinitionHandle, MutableFieldDefinition> _fieldDefCache;
        private Dictionary<PropertyDefinitionHandle, MutablePropertyDefinition> _propertyDefCache;
        private Dictionary<EventDefinitionHandle, MutableEventDefinition> _eventDefCache;
        private Dictionary<ParameterHandle, MutableParameterDefinition> _parameterDefCache;
        private Dictionary<GenericParameterHandle, MutableGenericParameter> _genericParameterCache;
        private Dictionary<TypeReferenceHandle, MutableTypeReference> _typeRefCache;
        private Dictionary<MemberReferenceHandle, object> _memberRefCache;
        private Dictionary<MethodDefinitionHandle, MutableMethodReference> _methodDefRefCache;
        private Dictionary<FieldDefinitionHandle, MutableFieldReference> _fieldDefRefCache;
        private Dictionary<FieldDefinitionHandle, TypeDefinitionHandle> _fieldDeclaringTypeCache;
        private Dictionary<MethodSpecificationHandle, MutableMethodReference> _methodSpecCache;
        private List<(MutableMethodReference Call, MethodDefinitionHandle Target)> _varArgCalls;
        private Dictionary<InterfaceImplementationHandle, MutableInterfaceImplementation> _interfaceImplementationCache;
        private Dictionary<GenericParameterConstraintHandle, MutableGenericParameterConstraint> _constraintCache;
        private Dictionary<AssemblyReferenceHandle, MutableAssemblyNameReference> _asmRefCache;
        private Dictionary<ModuleReferenceHandle, MutableModuleReference> _modRefCache;
        private TypeProvider _typeProvider;

        /// <summary>
        /// Reads an assembly from the specified file path.
        /// </summary>
        public MutableAssemblyDefinition Read(string fileName)
        {
            return Read(fileName, null);
        }

        /// <summary>
        /// Reads an assembly from the specified file path with reader parameters.
        /// </summary>
        public MutableAssemblyDefinition Read(string fileName, MutableReaderParameters parameters)
        {
            _fileName = fileName;
            var fileStream = new FileStream(fileName, FileMode.Open, FileAccess.Read);
            return Read(fileStream, parameters ?? new MutableReaderParameters());
        }

        /// <summary>
        /// Reads an assembly from a stream.
        /// </summary>
        public MutableAssemblyDefinition Read(Stream stream, MutableReaderParameters parameters)
        {
            _readMethodBodies = parameters?.ReadMethodBodies ?? true;

            // Read the input stream fully into memory so we can preserve the
            // original image bytes for writers (tests and rewrite scenarios may
            // overwrite Module.FileName to the output path before invoking a writer).
            if (stream is MemoryStream ms)
            {
                _originalImageBytes = ms.ToArray();
            }
            else
            {
                using var tmp = new MemoryStream();
                stream.CopyTo(tmp);
                _originalImageBytes = tmp.ToArray();
            }

            _peReader = new PEReader(new MemoryStream(_originalImageBytes));
            _metadataReader = _peReader.GetMetadataReader();

            InitializeCaches();

            if (parameters?.ReadSymbols == true)
            {
                OpenSymbols();
            }

            // Create assembly
            _assembly = ReadAssemblyDefinition();

            // Create main module
            _module = ReadModuleDefinition();
            _module.Assembly = _assembly;
            _module.FileName = _fileName;
            _module.OriginalImageBytes = _originalImageBytes;
            _assembly.Modules.Add(_module);
            _module.InitializeTypeSystem();

            // Read assembly references first
            ReadAssemblyReferences();
            ReadModuleReferences();
            ReadResources();

            // Read types
            ReadTypes();
            ResolveVarArgCalls();
            ReadExportedTypes();
            ReadSecurityDeclarations();

            // Preserve the managed entry point for executable assemblies.
            ReadEntryPoint();

            // Populate custom attributes once all definitions exist
            ReadCustomAttributes();

            CloseSymbols();

            return _assembly;
        }

        /// <summary>
        /// Opens the portable PDB associated with the image (embedded, or next to the file).
        /// Native Windows PDBs are not supported; in that case no debug info is read.
        /// </summary>
        private void OpenSymbols()
        {
            if (string.IsNullOrEmpty(_fileName))
            {
                return;
            }

            try
            {
                if (_peReader.TryOpenAssociatedPortablePdb(
                        _fileName,
                        path => File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null,
                        out var provider,
                        out _) && provider != null)
                {
                    _pdbProvider = provider;
                    _pdbReader = provider.GetMetadataReader();
                    _documentCache = new Dictionary<DocumentHandle, MutableDocument>();
                }
                else
                {
                    OpenNativeSymbols();
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException || ex is IOException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
                LoggerService.Logger.LogDebug($"MutableAssemblyReader: could not open symbols for '{_fileName}': {ex.Message}");
            }
        }

        /// <summary>
        /// Falls back to a native (Windows) PDB next to the image. Native PDBs are only read; output is always portable.
        /// </summary>
        private void OpenNativeSymbols()
        {
            string path = null;
            var directory = Path.GetDirectoryName(Path.GetFullPath(_fileName)) ?? string.Empty;
            foreach (var entry in _peReader.ReadDebugDirectory())
            {
                if (entry.Type != DebugDirectoryEntryType.CodeView)
                {
                    continue;
                }

                var candidate = Path.Combine(directory, Path.GetFileName(_peReader.ReadCodeViewDebugDirectoryData(entry).Path));
                if (File.Exists(candidate))
                {
                    path = candidate;
                    break;
                }
            }

            path ??= Path.ChangeExtension(_fileName, "pdb");
            if (File.Exists(path) && NativePdbReader.IsNativePdb(path))
            {
                _nativePdb = NativePdbReader.TryOpen(path, _metadataReader);
            }
        }

        private void CloseSymbols()
        {
            _nativePdb?.Dispose();
            _nativePdb = null;
            _pdbReader = null;
            _documentCache = null;
            _pdbProvider?.Dispose();
            _pdbProvider = null;
        }

        private MutableDocument GetDocument(DocumentHandle handle)
        {
            if (handle.IsNil)
            {
                return null;
            }

            if (_documentCache.TryGetValue(handle, out var cached))
            {
                return cached;
            }

            var row = _pdbReader.GetDocument(handle);
            var document = new MutableDocument(row.Name.IsNil ? string.Empty : _pdbReader.GetString(row.Name))
            {
                HashAlgorithm = row.HashAlgorithm.IsNil ? Guid.Empty : _pdbReader.GetGuid(row.HashAlgorithm),
                Language = row.Language.IsNil ? Guid.Empty : _pdbReader.GetGuid(row.Language),
                Hash = row.Hash.IsNil ? Array.Empty<byte>() : _pdbReader.GetBlobBytes(row.Hash)
            };
            _documentCache[handle] = document;
            return document;
        }

        /// <summary>
        /// Reads sequence points and lexical scopes for a method, anchoring them to the
        /// instruction objects that were just read (offsets are still the original ones here).
        /// </summary>
        private void ReadDebugInformation(MutableMethodBody body, MethodDefinitionHandle handle)
        {
            if ((_pdbReader == null && _nativePdb == null) || body.Instructions.Count == 0)
            {
                return;
            }

            var byOffset = new Dictionary<int, MutableInstruction>(body.Instructions.Count);
            foreach (var instruction in body.Instructions)
            {
                byOffset[instruction.Offset] = instruction;
            }

            var last = body.Instructions[body.Instructions.Count - 1];
            int ilLength = last.Offset + last.GetSize();

            if (_nativePdb != null)
            {
                _nativePdb.ReadMethod(body, MetadataTokens.GetToken(handle), byOffset, ilLength);
                return;
            }

            var debugInfo = _pdbReader.GetMethodDebugInformation(handle.ToDebugInformationHandle());
            if (!debugInfo.SequencePointsBlob.IsNil)
            {
                foreach (var point in debugInfo.GetSequencePoints())
                {
                    if (!byOffset.TryGetValue(point.Offset, out var anchor))
                    {
                        continue;
                    }

                    body.SequencePoints.Add(new MutableSequencePoint
                    {
                        Instruction = anchor,
                        Document = GetDocument(point.Document),
                        IsHidden = point.IsHidden,
                        StartLine = point.StartLine,
                        StartColumn = point.StartColumn,
                        EndLine = point.EndLine,
                        EndColumn = point.EndColumn
                    });
                }
            }

            foreach (var scopeHandle in _pdbReader.GetLocalScopes(handle))
            {
                var row = _pdbReader.GetLocalScope(scopeHandle);
                if (!byOffset.TryGetValue(row.StartOffset, out var start))
                {
                    continue;
                }

                byOffset.TryGetValue(row.EndOffset, out var end);
                var scope = new MutableLocalScope
                {
                    StartInstruction = start,
                    EndInstruction = row.EndOffset >= ilLength ? null : end
                };

                foreach (var variableHandle in row.GetLocalVariables())
                {
                    var variable = _pdbReader.GetLocalVariable(variableHandle);
                    scope.Variables.Add(new MutableScopeVariable
                    {
                        Index = variable.Index,
                        Name = _pdbReader.GetString(variable.Name),
                        IsDebuggerHidden = (variable.Attributes & LocalVariableAttributes.DebuggerHidden) != 0
                    });
                }

                body.Scopes.Add(scope);
            }
        }

        private void ResolveVarArgCalls()
        {
            foreach (var (call, target) in _varArgCalls)
            {
                if (_methodDefCache.TryGetValue(target, out var definition))
                {
                    call.VarArgDefinition = definition;
                }
            }
        }

        private void ReadExportedTypes()
        {
            var cache = new Dictionary<ExportedTypeHandle, MutableExportedType>();
            foreach (var handle in _metadataReader.ExportedTypes)
            {
                ReadExportedType(handle, cache);
            }
        }

        private MutableExportedType ReadExportedType(ExportedTypeHandle handle, Dictionary<ExportedTypeHandle, MutableExportedType> cache)
        {
            if (cache.TryGetValue(handle, out var cached))
                return cached;

            var row = _metadataReader.GetExportedType(handle);
            object scope = null;
            if (row.Implementation.Kind == HandleKind.AssemblyReference)
            {
                _asmRefCache.TryGetValue((AssemblyReferenceHandle)row.Implementation, out var assembly);
                scope = assembly;
            }
            else if (row.Implementation.Kind == HandleKind.ExportedType)
            {
                scope = ReadExportedType((ExportedTypeHandle)row.Implementation, cache);
            }

            // Types implemented in another module of a multi-module assembly are not supported.
            if (scope == null)
                return null;

            // Not NamespaceDefinition-based: the namespace of a nested entry is empty.
            var exported = new MutableExportedType
            {
                Namespace = row.Namespace.IsNil ? string.Empty : _metadataReader.GetString(row.Namespace),
                Name = _metadataReader.GetString(row.Name),
                Scope = scope,
                Attributes = row.Attributes,
                TypeDefinitionId = row.GetTypeDefinitionId()
            };
            cache[handle] = exported;
            _module.ExportedTypes.Add(exported);
            return exported;
        }

        private void ReadSecurityDeclarations()
        {
            foreach (var handle in _metadataReader.DeclarativeSecurityAttributes)
            {
                var row = _metadataReader.GetDeclarativeSecurityAttribute(handle);
                List<MutableSecurityDeclaration> target = null;
                if (row.Parent.Kind == HandleKind.AssemblyDefinition)
                {
                    target = _assembly.SecurityDeclarations;
                }
                else if (row.Parent.Kind == HandleKind.TypeDefinition &&
                         _typeDefCache.TryGetValue((TypeDefinitionHandle)row.Parent, out var type))
                {
                    target = type.SecurityDeclarations;
                }
                else if (row.Parent.Kind == HandleKind.MethodDefinition &&
                         _methodDefCache.TryGetValue((MethodDefinitionHandle)row.Parent, out var method))
                {
                    target = method.SecurityDeclarations;
                }

                target?.Add(new MutableSecurityDeclaration
                {
                    Action = (System.Security.Permissions.SecurityAction)row.Action,
                    PermissionSet = _metadataReader.GetBlobBytes(row.PermissionSet)
                });
            }
        }

        private byte[] ReadMarshalDescriptor(BlobHandle handle) =>
            handle.IsNil ? null : _metadataReader.GetBlobBytes(handle);

        private MutableCallSite ReadCallSite(int token, MutableMethodBody body)
        {
            var signature = _metadataReader.GetStandaloneSignature((StandaloneSignatureHandle)MetadataTokens.Handle(token));
            var method = body.Method;
            return TypeProvider.CreateCallSite(signature.DecodeMethodSignature(
                GetTypeProvider(),
                new GenericContext(method?.DeclaringType, method)));
        }

        private void InitializeCaches()
        {
            _varArgCalls = new List<(MutableMethodReference, MethodDefinitionHandle)>();
            _interfaceImplementationCache = new Dictionary<InterfaceImplementationHandle, MutableInterfaceImplementation>();
            _constraintCache = new Dictionary<GenericParameterConstraintHandle, MutableGenericParameterConstraint>();
            _typeDefCache = new Dictionary<TypeDefinitionHandle, MutableTypeDefinition>();
            _methodDefCache = new Dictionary<MethodDefinitionHandle, MutableMethodDefinition>();
            _fieldDefCache = new Dictionary<FieldDefinitionHandle, MutableFieldDefinition>();
            _propertyDefCache = new Dictionary<PropertyDefinitionHandle, MutablePropertyDefinition>();
            _eventDefCache = new Dictionary<EventDefinitionHandle, MutableEventDefinition>();
            _parameterDefCache = new Dictionary<ParameterHandle, MutableParameterDefinition>();
            _genericParameterCache = new Dictionary<GenericParameterHandle, MutableGenericParameter>();
            _typeRefCache = new Dictionary<TypeReferenceHandle, MutableTypeReference>();
            _memberRefCache = new Dictionary<MemberReferenceHandle, object>();
            _methodDefRefCache = new Dictionary<MethodDefinitionHandle, MutableMethodReference>();
            _fieldDefRefCache = new Dictionary<FieldDefinitionHandle, MutableFieldReference>();
            _fieldDeclaringTypeCache = new Dictionary<FieldDefinitionHandle, TypeDefinitionHandle>();
            _methodSpecCache = new Dictionary<MethodSpecificationHandle, MutableMethodReference>();
            _asmRefCache = new Dictionary<AssemblyReferenceHandle, MutableAssemblyNameReference>();
            _modRefCache = new Dictionary<ModuleReferenceHandle, MutableModuleReference>();
            _typeProvider = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private TypeProvider GetTypeProvider()
        {
            return _typeProvider ??= new TypeProvider(_module, _metadataReader, _asmRefCache, ReadTypeReference);
        }

        private MutableAssemblyDefinition ReadAssemblyDefinition()
        {
            if (!_metadataReader.IsAssembly)
            {
                // Module without assembly manifest
                return new MutableAssemblyDefinition(new MutableAssemblyNameDefinition("module", new Version(0, 0, 0, 0)));
            }

            var asmDef = _metadataReader.GetAssemblyDefinition();
            var name = new MutableAssemblyNameDefinition(
                _metadataReader.GetString(asmDef.Name),
                asmDef.Version)
            {
                Culture = _metadataReader.GetString(asmDef.Culture),
                PublicKey = _metadataReader.GetBlobBytes(asmDef.PublicKey),
                HashAlgorithm = (System.Configuration.Assemblies.AssemblyHashAlgorithm)asmDef.HashAlgorithm,
                Attributes = (AssemblyNameFlags)asmDef.Flags
            };

            return new MutableAssemblyDefinition(name);
        }

        private MutableModuleDefinition ReadModuleDefinition()
        {
            var moduleDef = _metadataReader.GetModuleDefinition();
            var moduleName = _metadataReader.GetString(moduleDef.Name);

            var kind = MutableModuleKind.Dll;
            if (_peReader.PEHeaders.IsExe)
            {
                kind = _peReader.PEHeaders.PEHeader.Subsystem == Subsystem.WindowsCui
                    ? MutableModuleKind.Console
                    : MutableModuleKind.Windows;
            }

            var module = new MutableModuleDefinition(moduleName, kind)
            {
                Mvid = _metadataReader.GetGuid(moduleDef.Mvid),
                RuntimeVersion = _metadataReader.MetadataVersion
            };

            var corFlags = _peReader.PEHeaders.CorHeader?.Flags ?? CorFlags.ILOnly;
            var attributes = MutableModuleAttributes.ILOnly;
            if ((corFlags & CorFlags.Requires32Bit) != 0)
                attributes |= MutableModuleAttributes.Required32Bit;
            if ((corFlags & CorFlags.Prefers32Bit) != 0)
                attributes |= MutableModuleAttributes.Preferred32Bit;
            if ((corFlags & CorFlags.StrongNameSigned) != 0)
                attributes |= MutableModuleAttributes.StrongNameSigned;
            module.Attributes = attributes;
            _entryPointToken = (int)(_peReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0);

            return module;
        }

        private void ReadAssemblyReferences()
        {
            foreach (var handle in _metadataReader.AssemblyReferences)
            {
                var asmRef = _metadataReader.GetAssemblyReference(handle);
                var reference = new MutableAssemblyNameReference(
                    _metadataReader.GetString(asmRef.Name),
                    asmRef.Version)
                {
                    Culture = _metadataReader.GetString(asmRef.Culture),
                    PublicKeyToken = _metadataReader.GetBlobBytes(asmRef.PublicKeyOrToken),
                    Attributes = (AssemblyNameFlags)asmRef.Flags
                };

                _asmRefCache[handle] = reference;
                _module.AssemblyReferences.Add(reference);
            }
        }

        private void ReadModuleReferences()
        {
            var moduleReferenceCount = _metadataReader.GetTableRowCount(TableIndex.ModuleRef);
            for (int i = 1; i <= moduleReferenceCount; i++)
            {
                var handle = MetadataTokens.ModuleReferenceHandle(i);
                var moduleRefDef = _metadataReader.GetModuleReference(handle);
                var moduleRef = new MutableModuleReference(_metadataReader.GetString(moduleRefDef.Name));
                _modRefCache[handle] = moduleRef;
                _module.ModuleReferences.Add(moduleRef);
            }
        }

        private void ReadResources()
        {
            foreach (var handle in _metadataReader.ManifestResources)
            {
                var resource = _metadataReader.GetManifestResource(handle);
                var name = _metadataReader.GetString(resource.Name);
                var attributes = (MutableManifestResourceAttributes)resource.Attributes;

                if (resource.Implementation.IsNil)
                {
                    var data = ReadEmbeddedResourceData(resource.Offset);
                    _module.Resources.Add(new MutableEmbeddedResource(name, attributes, data));
                    continue;
                }

                if (resource.Implementation.Kind == HandleKind.AssemblyReference)
                {
                    var assemblyRef = _asmRefCache[(AssemblyReferenceHandle)resource.Implementation];
                    _module.Resources.Add(new MutableAssemblyLinkedResource(name, attributes, assemblyRef));
                }
            }
        }

        private byte[] ReadEmbeddedResourceData(long offset)
        {
            var resources = _peReader.PEHeaders.CorHeader?.ResourcesDirectory;
            if (resources == null || resources.Value.RelativeVirtualAddress <= 0)
                return Array.Empty<byte>();

            var sectionData = _peReader.GetSectionData(checked((int)(resources.Value.RelativeVirtualAddress + offset)));
            var reader = sectionData.GetReader();
            if (reader.Length < sizeof(int))
                return Array.Empty<byte>();

            int length = reader.ReadInt32();
            if (length < 0 || length > reader.RemainingBytes)
                return Array.Empty<byte>();

            return reader.ReadBytes(length);
        }

        private void ReadTypes()
        {
            // First pass: create all type definitions
            foreach (var handle in _metadataReader.TypeDefinitions)
            {
                var typeDef = _metadataReader.GetTypeDefinition(handle);
                var ns = _metadataReader.GetString(typeDef.Namespace);
                var name = _metadataReader.GetString(typeDef.Name);

                // baseType may be NULL if handle of base type has not been added into cache yet
                var baseType = ReadTypeReference(typeDef.BaseType);
                var type = new MutableTypeDefinition(ns, name, typeDef.Attributes, baseType)
                {
                    MetadataToken = MetadataTokens.GetToken(handle)
                };
                var layout = typeDef.GetLayout();
                type.PackingSize = layout.PackingSize;
                type.ClassSize = layout.Size;
                type.Module = _module;
                type.IsValueType = IsValueType(typeDef);
                type.IsEnum = IsEnum(typeDef);

                _typeDefCache[handle] = type;

                foreach (var fieldHandle in typeDef.GetFields())
                {
                    _fieldDeclaringTypeCache[fieldHandle] = handle;
                }

                // Add to module or declaring type
                if (typeDef.IsNested)
                {
                    // Will be added to parent in second pass; defer registering until declaring type is known
                }
                else
                {
                    _module.RegisterType(type);
                }
            }

            // set BaseType if it was not set in first step
            foreach (var handle in _metadataReader.TypeDefinitions)
            {
                var type = _typeDefCache[handle];
                if (type.BaseType == null)
                {
                    var typeDef = _metadataReader.GetTypeDefinition(handle);
                    var baseType = ReadTypeReference(typeDef.BaseType);
                    if (baseType != null)
                    {
                        // found BaseType in cache
                        type.BaseType = baseType;
                    }
                }
            }

            // Second pass: set up nesting relationships
            foreach (var handle in _metadataReader.TypeDefinitions)
            {
                var typeDef = _metadataReader.GetTypeDefinition(handle);
                if (typeDef.IsNested && _typeDefCache.TryGetValue(handle, out var nestedType))
                {
                    var declaringHandle = typeDef.GetDeclaringType();
                    if (_typeDefCache.TryGetValue(declaringHandle, out var declaringType))
                    {
                        nestedType.DeclaringType = declaringType;
                        declaringType.NestedTypes.Add(nestedType);

                        // Ensure nested types are also registered for fast lookup
                        _module.RegisterType(nestedType);
                    }
                }
            }

            // Third pass: read members
            foreach (var handle in _metadataReader.TypeDefinitions)
            {
                if (!_typeDefCache.TryGetValue(handle, out var type))
                    continue;

                var typeDef = _metadataReader.GetTypeDefinition(handle);

                // Read fields
                var fieldHandles = typeDef.GetFields();
                if (fieldHandles.Count > 0 &&
                    type.Fields.Capacity < type.Fields.Count + fieldHandles.Count)
                {
                    type.Fields.Capacity = type.Fields.Count + fieldHandles.Count;
                }
                foreach (var fieldHandle in fieldHandles)
                {
                    var field = ReadFieldDefinition(fieldHandle, type);
                    // Register field into type (adds to list and fast map)
                    type.RegisterField(field);
                }

                // Read methods
                var methodHandles = typeDef.GetMethods();
                if (methodHandles.Count > 0 &&
                    type.Methods.Capacity < type.Methods.Count + methodHandles.Count)
                {
                    type.Methods.Capacity = type.Methods.Count + methodHandles.Count;
                }
                foreach (var methodHandle in methodHandles)
                {
                    var method = ReadMethodDefinition(methodHandle, type);
                    type.Methods.Add(method);
                }

                // Read explicit method implementations
                var methodImplementations = typeDef.GetMethodImplementations();
                if (methodImplementations.Count > 0 &&
                    type.MethodImplementations.Capacity < type.MethodImplementations.Count + methodImplementations.Count)
                {
                    type.MethodImplementations.Capacity = type.MethodImplementations.Count + methodImplementations.Count;
                }
                foreach (var implHandle in methodImplementations)
                {
                    var impl = _metadataReader.GetMethodImplementation(implHandle);
                    var body = ResolveMethodHandle(impl.MethodBody);
                    var declaration = ResolveMethodHandle(impl.MethodDeclaration);
                    if (body != null && declaration != null)
                    {
                        type.MethodImplementations.Add(new MutableMethodImplementation(body, declaration));
                    }
                }

                // Read interfaces
                var interfaceImplementations = typeDef.GetInterfaceImplementations();
                if (interfaceImplementations.Count > 0 &&
                    type.Interfaces.Capacity < type.Interfaces.Count + interfaceImplementations.Count)
                {
                    type.Interfaces.Capacity = type.Interfaces.Count + interfaceImplementations.Count;
                }
                foreach (var ifaceImpl in interfaceImplementations)
                {
                    var impl = _metadataReader.GetInterfaceImplementation(ifaceImpl);
                    var ifaceType = ReadTypeReference(impl.Interface);
                    if (ifaceType != null)
                    {
                        var implementation = new MutableInterfaceImplementation(ifaceType);
                        _interfaceImplementationCache[ifaceImpl] = implementation;
                        type.Interfaces.Add(implementation);
                    }
                }

                // Read generic parameters
                var typeGenericParameters = typeDef.GetGenericParameters();
                if (typeGenericParameters.Count > 0 &&
                    type.GenericParameters.Capacity < type.GenericParameters.Count + typeGenericParameters.Count)
                {
                    type.GenericParameters.Capacity = type.GenericParameters.Count + typeGenericParameters.Count;
                }
                foreach (var gpHandle in typeGenericParameters)
                {
                    var gp = ReadGenericParameter(gpHandle, type);
                    type.GenericParameters.Add(gp);
                }
            }

            // Fourth pass: read properties and events (need method definitions first)
            foreach (var handle in _metadataReader.TypeDefinitions)
            {
                if (!_typeDefCache.TryGetValue(handle, out var type))
                    continue;

                var typeDef = _metadataReader.GetTypeDefinition(handle);

                // Read properties
                var propertyHandles = typeDef.GetProperties();
                if (propertyHandles.Count > 0 &&
                    type.Properties.Capacity < type.Properties.Count + propertyHandles.Count)
                {
                    type.Properties.Capacity = type.Properties.Count + propertyHandles.Count;
                }
                foreach (var propHandle in propertyHandles)
                {
                    var prop = ReadPropertyDefinition(propHandle, type);
                    type.Properties.Add(prop);
                }

                // Read events
                var eventHandles = typeDef.GetEvents();
                if (eventHandles.Count > 0 &&
                    type.Events.Capacity < type.Events.Count + eventHandles.Count)
                {
                    type.Events.Capacity = type.Events.Count + eventHandles.Count;
                }
                foreach (var evtHandle in eventHandles)
                {
                    var evt = ReadEventDefinition(evtHandle, type);
                    type.Events.Add(evt);
                }
            }
        }

        private void ReadEntryPoint()
        {
            if (_entryPointToken == 0)
                return;

            var handle = MetadataTokens.EntityHandle(_entryPointToken);
            if (handle.Kind != HandleKind.MethodDefinition)
                return;

            if (ResolveMethodDefinitionReference((MethodDefinitionHandle)handle) is MutableMethodDefinition method)
            {
                _module.EntryPoint = method;
                _assembly.EntryPoint = method;
            }
        }

        private MutableFieldDefinition ReadFieldDefinition(FieldDefinitionHandle handle, MutableTypeDefinition declaringType)
        {
            var fieldDef = _metadataReader.GetFieldDefinition(handle);
            var name = _metadataReader.GetString(fieldDef.Name);

            // Decode field type from signature
            var signature = fieldDef.DecodeSignature(GetTypeProvider(), null);

            var field = new MutableFieldDefinition(name, fieldDef.Attributes, signature)
            {
                DeclaringType = declaringType,
                MetadataToken = MetadataTokens.GetToken(handle)
            };

            field.MarshalDescriptor = ReadMarshalDescriptor(fieldDef.GetMarshallingDescriptor());

            // Preserve FieldLayout table entries used by explicit-layout structs.
            field.Offset = fieldDef.GetOffset();

            // Read initial value if present
            if ((fieldDef.Attributes & FieldAttributes.HasFieldRVA) != 0)
            {
                var rva = fieldDef.GetRelativeVirtualAddress();
                if (rva != 0)
                {
                    var size = GetFieldInitialValueSize(signature);
                    if (size > 0)
                    {
                        var rvaMemoryBlock = _peReader.GetSectionData(rva);
                        if (rvaMemoryBlock.Length > 0)
                        {
                            var reader = rvaMemoryBlock.GetReader(0, size);
                            field.InitialValue = reader.ReadBytes(size);
                        }
                    }
                }
            }

            // Read constant value
            if ((fieldDef.Attributes & FieldAttributes.HasDefault) != 0)
            {
                var constant = fieldDef.GetDefaultValue();
                if (!constant.IsNil)
                {
                    field.Constant = ReadConstant(_metadataReader.GetConstant(constant));
                }
            }

            _fieldDefCache[handle] = field;
            return field;
        }

        private int GetFieldInitialValueSize(MutableTypeReference fieldType)
        {
            if (fieldType is MutableTypeDefinition typeDefinition && typeDefinition.ClassSize > 0)
                return typeDefinition.ClassSize;

            var resolvedType = _module.GetType(fieldType?.FullName);
            if (resolvedType?.ClassSize > 0)
                return resolvedType.ClassSize;

            var fullName = fieldType?.FullName;
            switch (fullName)
            {
                case "System.Boolean":
                case "System.Byte":
                case "System.SByte":
                    return 1;
                case "System.Char":
                case "System.Int16":
                case "System.UInt16":
                    return 2;
                case "System.Int32":
                case "System.UInt32":
                case "System.Single":
                    return 4;
                case "System.Int64":
                case "System.UInt64":
                case "System.Double":
                    return 8;
                default:
                    return 0;
            }
        }

        private MutableMethodDefinition ReadMethodDefinition(MethodDefinitionHandle handle, MutableTypeDefinition declaringType)
        {
            var methodDef = _metadataReader.GetMethodDefinition(handle);
            var name = _metadataReader.GetString(methodDef.Name);

            var method = new MutableMethodDefinition(name, methodDef.Attributes, _module.TypeSystem?.Void)
            {
                DeclaringType = declaringType,
                ImplAttributes = methodDef.ImplAttributes,
                MetadataToken = MetadataTokens.GetToken(handle)
            };

            // Decode method signature with generic context (type + method).
            var signature = methodDef.DecodeSignature(
                GetTypeProvider(),
                new GenericContext(declaringType, method));

            method.ReturnType = signature.ReturnType;
            method.HasThis = signature.Header.IsInstance;
            if (signature.Header.CallingConvention == SignatureCallingConvention.VarArgs)
            {
                method.CallingConvention = MutableCallingConvention.VarArg;
            }

            // Populate parameters from signature first (parameter rows may be absent).
            if (signature.ParameterTypes.Length > 0)
            {
                method.Parameters.Capacity = signature.ParameterTypes.Length;
            }
            for (int i = 0; i < signature.ParameterTypes.Length; i++)
            {
                method.Parameters.Add(new MutableParameterDefinition($"param{i}", ParameterAttributes.None, signature.ParameterTypes[i])
                {
                    Index = i,
                    PlaceholderName = $"param{i}"
                });
            }

            // Read parameter rows (names/attributes/defaults) and apply to signature parameters.
            foreach (var paramHandle in methodDef.GetParameters())
            {
                var paramDef = _metadataReader.GetParameter(paramHandle);
                // Sequence number 0 describes the return value.
                var paramIndex = paramDef.SequenceNumber - 1;
                if (paramIndex >= method.Parameters.Count)
                {
                    continue;
                }

                MutableParameterDefinition param;
                if (paramIndex < 0)
                {
                    param = method.ReturnParameter = new MutableParameterDefinition(null, ParameterAttributes.None, method.ReturnType);
                }
                else
                {
                    param = method.Parameters[paramIndex];
                }

                param.PlaceholderName = null;
                param.Name = _metadataReader.GetString(paramDef.Name);
                param.Attributes = paramDef.Attributes;
                param.Index = paramIndex;
                param.MarshalDescriptor = ReadMarshalDescriptor(paramDef.GetMarshallingDescriptor());
                param.MarshalDescriptor = ReadMarshalDescriptor(paramDef.GetMarshallingDescriptor());

                if ((paramDef.Attributes & ParameterAttributes.HasDefault) != 0)
                {
                    var constant = paramDef.GetDefaultValue();
                    if (!constant.IsNil)
                    {
                        param.DefaultValue = ReadConstant(_metadataReader.GetConstant(constant));
                    }
                }

                _parameterDefCache[paramHandle] = param;
            }

            // Read generic parameters
            var methodGenericParameters = methodDef.GetGenericParameters();
            if (methodGenericParameters.Count > 0 &&
                method.GenericParameters.Capacity < methodGenericParameters.Count)
            {
                method.GenericParameters.Capacity = methodGenericParameters.Count;
            }
            foreach (var gpHandle in methodGenericParameters)
            {
                var gp = ReadGenericParameter(gpHandle, method);
                method.GenericParameters.Add(gp);
            }

            // Read P/Invoke metadata (ImplMap/ModuleRef).
            if (method.IsPInvokeImpl)
            {
                try
                {
                    var import = methodDef.GetImport();
                    MutableModuleReference moduleRef = null;

                    if (!import.Module.IsNil)
                    {
                        if (!_modRefCache.TryGetValue(import.Module, out moduleRef))
                        {
                            var modDef = _metadataReader.GetModuleReference(import.Module);
                            moduleRef = new MutableModuleReference(_metadataReader.GetString(modDef.Name));
                            _modRefCache[import.Module] = moduleRef;
                            _module.ModuleReferences.Add(moduleRef);
                        }
                    }

                    var entryPoint = !import.Name.IsNil ? _metadataReader.GetString(import.Name) : name;
                    method.PInvokeInfo = new MutablePInvokeInfo
                    {
                        EntryPoint = entryPoint,
                        Module = moduleRef,
                        Attributes = (int)import.Attributes
                    };
                }
                catch
                {
                    // Ignore malformed import metadata.
                }
            }

            // Read method body if present
            var rva = methodDef.RelativeVirtualAddress;
            if (_readMethodBodies && rva != 0 && !method.IsAbstract && !method.IsPInvokeImpl)
            {
                try
                {
                    ReadMethodBody(method, rva, handle);
                }
                catch
                {
                    // Skip methods with unreadable bodies
                }
            }

            _methodDefCache[handle] = method;
            return method;
        }

        private void ReadMethodBody(MutableMethodDefinition method, int rva, MethodDefinitionHandle methodHandle)
        {
            var body = _peReader.GetMethodBody(rva);
            method.Body = new MutableMethodBody(method)
            {
                MaxStackSize = body.MaxStack,
                InitLocals = body.LocalVariablesInitialized
            };

            // Read local variables
            if (!body.LocalSignature.IsNil)
            {
                var localSig = _metadataReader.GetStandaloneSignature(body.LocalSignature);
                var locals = localSig.DecodeLocalSignature(
                    GetTypeProvider(),
                    new GenericContext(method.DeclaringType, method));

                if (locals.Length > 0 && method.Body.Variables.Capacity < locals.Length)
                {
                    method.Body.Variables.Capacity = locals.Length;
                }

                for (int i = 0; i < locals.Length; i++)
                {
                    var localType = locals[i];
                    var isPinned = false;
                    if (localType is MutablePinnedType pinnedType)
                    {
                        localType = pinnedType.ElementType;
                        isPinned = true;
                    }

                    var variable = new MutableVariableDefinition(localType)
                    {
                        Index = i,
                        IsPinned = isPinned
                    };
                    method.Body.Variables.Add(variable);
                }
            }

            // Read IL
            ReadIL(method.Body, body.GetILBytes());

            // Read exception handlers
            if (body.ExceptionRegions.Length > 0 && method.Body.ExceptionHandlers.Capacity < body.ExceptionRegions.Length)
            {
                method.Body.ExceptionHandlers.Capacity = body.ExceptionRegions.Length;
            }
            foreach (var region in body.ExceptionRegions)
            {
                var handler = new MutableExceptionHandler
                {
                    HandlerType = (MutableExceptionHandlerType)region.Kind,
                    TryStart = GetInstructionAtOffset(method.Body, region.TryOffset),
                    TryEnd = GetInstructionAtOffset(method.Body, region.TryOffset + region.TryLength),
                    HandlerStart = GetInstructionAtOffset(method.Body, region.HandlerOffset),
                    HandlerEnd = GetInstructionAtOffset(method.Body, region.HandlerOffset + region.HandlerLength),
                };

                if (region.Kind == ExceptionRegionKind.Catch)
                {
                    handler.CatchType = ReadTypeReference(region.CatchType);
                }
                else if (region.Kind == ExceptionRegionKind.Filter)
                {
                    handler.FilterStart = GetInstructionAtOffset(method.Body, region.FilterOffset);
                }

                method.Body.ExceptionHandlers.Add(handler);
            }

            // Read portable PDB debug info (sequence points, scopes) if symbols were requested.
            try
            {
                ReadDebugInformation(method.Body, methodHandle);
            }
            catch (Exception ex) when (ex is BadImageFormatException || ex is InvalidOperationException || ex is System.Runtime.InteropServices.COMException)
            {
                method.Body.SequencePoints.Clear();
                method.Body.Scopes.Clear();
            }
        }

        private void ReadIL(MutableMethodBody body, byte[] ilBytes)
        {
            if (ilBytes == null || ilBytes.Length == 0)
                return;

            // Heuristic: average IL instruction width is typically >= 2 bytes.
            int estimatedInstructionCount = Math.Max(4, ilBytes.Length / 2);
            var instructions = body.Instructions;
            if (instructions.Capacity < estimatedInstructionCount)
            {
                instructions.Capacity = estimatedInstructionCount;
            }

            var offsetToInstruction = new Dictionary<int, MutableInstruction>(estimatedInstructionCount);

            int position = 0;
            while (position < ilBytes.Length)
            {
                int offset = position;
                var opCode = ReadOpCode(ilBytes, ref position);
                var instruction = new MutableInstruction(opCode)
                {
                    Offset = offset
                };

                // Read operand
                instruction.Operand = ReadOperand(opCode, ilBytes, ref position, body);

                instructions.Add(instruction);
                offsetToInstruction[offset] = instruction;
            }

            // Resolve branch targets
            foreach (var instruction in instructions)
            {
                if (instruction.Operand is int targetOffset)
                {
                    if (instruction.OpCode.OperandType == MutableOperandType.InlineBrTarget ||
                        instruction.OpCode.OperandType == MutableOperandType.ShortInlineBrTarget)
                    {
                        var absoluteTarget = instruction.Offset + instruction.GetSize() + targetOffset;
                        if (offsetToInstruction.TryGetValue(absoluteTarget, out var target))
                        {
                            instruction.Operand = target;
                        }
                        else
                        {
                            throw new InvalidOperationException(
                                $"Unable to resolve branch target while reading '{body.Method?.FullName}'. " +
                                $"Instruction IL_{instruction.Offset:X4} points to missing target IL_{absoluteTarget:X4}.");
                        }
                    }
                }
                else if (instruction.Operand is int[] switchTargets)
                {
                    var targets = new MutableInstruction[switchTargets.Length];
                    // Switch target offsets are relative to the instruction immediately
                    // after the jump table. At this stage Operand is still int[], so
                    // MutableInstruction.GetSize() cannot infer jump table length.
                    var baseOffset = instruction.Offset + instruction.OpCode.Size + 4 + (switchTargets.Length * 4);
                    for (int i = 0; i < switchTargets.Length; i++)
                    {
                        var absoluteTarget = baseOffset + switchTargets[i];
                        if (offsetToInstruction.TryGetValue(absoluteTarget, out var target))
                        {
                            targets[i] = target;
                        }
                        else
                        {
                            throw new InvalidOperationException(
                                $"Unable to resolve switch target while reading '{body.Method?.FullName}'. " +
                                $"Instruction IL_{instruction.Offset:X4}, case {i}, points to missing target IL_{absoluteTarget:X4}.");
                        }
                    }
                    instruction.Operand = targets;
                }
            }

        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private MutableOpCode ReadOpCode(byte[] ilBytes, ref int position)
        {
            byte b = ilBytes[position++];
            if (b == 0xFE)
            {
                return MutableOpCodeLookup.GetTwoByteOpCode(ilBytes[position++]);
            }
            return MutableOpCodeLookup.GetSingleByteOpCode(b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private MutableOpCode GetOpCode(short value)
        {
            // Map opcode value to MutableOpCode
            // This is a simplified version - a full implementation would use a lookup table
            return MutableOpCodeLookup.GetOpCode(value);
        }

        private object ReadOperand(MutableOpCode opCode, byte[] ilBytes, ref int position, MutableMethodBody body)
        {
            switch (opCode.OperandType)
            {
                case MutableOperandType.InlineNone:
                    return null;

                case MutableOperandType.ShortInlineBrTarget:
                    return (int)(sbyte)ilBytes[position++];

                case MutableOperandType.InlineBrTarget:
                    return ReadInt32(ilBytes, ref position);

                case MutableOperandType.ShortInlineI:
                    return opCode.Name == "ldc.i4.s" ? (object)(sbyte)ilBytes[position++] : (object)ilBytes[position++];

                case MutableOperandType.InlineI:
                    return ReadInt32(ilBytes, ref position);

                case MutableOperandType.InlineI8:
                    return ReadInt64(ilBytes, ref position);

                case MutableOperandType.ShortInlineR:
                    return ReadSingle(ilBytes, ref position);

                case MutableOperandType.InlineR:
                    return ReadDouble(ilBytes, ref position);

                case MutableOperandType.InlineString:
                    var stringToken = ReadInt32(ilBytes, ref position);
                    var userStringHandle = MetadataTokens.UserStringHandle(stringToken & 0x00FFFFFF);
                    return _metadataReader.GetUserString(userStringHandle);

                case MutableOperandType.InlineMethod:
                    var methodToken = ReadInt32(ilBytes, ref position);
                    return ResolveMethodToken(methodToken);

                case MutableOperandType.InlineField:
                    var fieldToken = ReadInt32(ilBytes, ref position);
                    return ResolveFieldToken(fieldToken);

                case MutableOperandType.InlineType:
                    var typeToken = ReadInt32(ilBytes, ref position);
                    return ResolveTypeToken(typeToken);

                case MutableOperandType.InlineTok:
                    var token = ReadInt32(ilBytes, ref position);
                    return ResolveToken(token);

                case MutableOperandType.InlineSig:
                    return ReadCallSite(ReadInt32(ilBytes, ref position), body);

                case MutableOperandType.ShortInlineVar:
                    var varIndex = ilBytes[position++];
                    return varIndex < body.Variables.Count ? body.Variables[varIndex] : null;

                case MutableOperandType.InlineVar:
                    var varIndex2 = ReadUInt16(ilBytes, ref position);
                    return varIndex2 < body.Variables.Count ? body.Variables[varIndex2] : null;

                case MutableOperandType.ShortInlineArg:
                    return ilBytes[position++]; // Argument index

                case MutableOperandType.InlineArg:
                    return ReadUInt16(ilBytes, ref position); // Argument index

                case MutableOperandType.InlineSwitch:
                    var count = ReadInt32(ilBytes, ref position);
                    var targets = new int[count];
                    for (int i = 0; i < count; i++)
                    {
                        targets[i] = ReadInt32(ilBytes, ref position);
                    }
                    return targets;

                default:
                    return null;
            }
        }

        private int ReadInt32(byte[] bytes, ref int position)
        {
            var value = BitConverter.ToInt32(bytes, position);
            position += 4;
            return value;
        }

        private long ReadInt64(byte[] bytes, ref int position)
        {
            var value = BitConverter.ToInt64(bytes, position);
            position += 8;
            return value;
        }

        private ushort ReadUInt16(byte[] bytes, ref int position)
        {
            var value = BitConverter.ToUInt16(bytes, position);
            position += 2;
            return value;
        }

        private float ReadSingle(byte[] bytes, ref int position)
        {
            var value = BitConverter.ToSingle(bytes, position);
            position += 4;
            return value;
        }

        private double ReadDouble(byte[] bytes, ref int position)
        {
            var value = BitConverter.ToDouble(bytes, position);
            position += 8;
            return value;
        }

        private MutableMethodReference ResolveMethodToken(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                return ResolveMethodDefinitionReference((MethodDefinitionHandle)handle);
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                return ResolveMemberReference((MemberReferenceHandle)handle) as MutableMethodReference;
            }
            else if (handle.Kind == HandleKind.MethodSpecification)
            {
                return ResolveMethodSpecification((MethodSpecificationHandle)handle);
            }
            return null;
        }

        private MutableFieldReference ResolveFieldToken(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.FieldDefinition)
            {
                var fieldHandle = (FieldDefinitionHandle)handle;
                if (_fieldDefCache.TryGetValue(fieldHandle, out var field))
                    return field;

                if (_fieldDefRefCache.TryGetValue(fieldHandle, out var cachedRef))
                    return cachedRef;

                var fieldDef = _metadataReader.GetFieldDefinition(fieldHandle);
                var name = _metadataReader.GetString(fieldDef.Name);
                MutableTypeReference declaringType = null;
                if (_fieldDeclaringTypeCache.TryGetValue(fieldHandle, out var declaringTypeHandle))
                {
                    declaringType = ReadTypeReference(declaringTypeHandle);
                }
                var fieldType = fieldDef.DecodeSignature(GetTypeProvider(), null);
                var fieldDefinition = ResolveFieldDefinitionReference(name, declaringType);
                if (fieldDefinition != null &&
                    TryCreateSelfGenericFieldReference(fieldDefinition, declaringTypeHandle, out var selfGenericFieldReference))
                {
                    _fieldDefRefCache[fieldHandle] = selfGenericFieldReference;
                    return selfGenericFieldReference;
                }

                var fieldRef = (MutableFieldReference)(fieldDefinition ?? new MutableFieldReference(name, fieldType, declaringType));
                _fieldDefRefCache[fieldHandle] = fieldRef;
                return fieldRef;
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                return ResolveMemberReference((MemberReferenceHandle)handle) as MutableFieldReference;
            }
            return null;
        }

        private bool TryCreateSelfGenericFieldReference(
            MutableFieldDefinition fieldDefinition,
            EntityHandle declaringTypeHandle,
            out MutableFieldReference fieldReference)
        {
            fieldReference = null;
            if (!(fieldDefinition?.DeclaringType is MutableTypeDefinition declaringType))
                return false;

            var genericParameterCount = declaringType.GenericParameters.Count;
            if (genericParameterCount == 0 && declaringTypeHandle.Kind == HandleKind.TypeDefinition)
            {
                genericParameterCount = _metadataReader.GetTypeDefinition((TypeDefinitionHandle)declaringTypeHandle)
                    .GetGenericParameters()
                    .Count;
            }

            if (genericParameterCount == 0)
                return false;

            var genericDeclaringType = new MutableGenericInstanceType(declaringType, genericParameterCount);
            for (int i = 0; i < genericParameterCount; i++)
            {
                var parameter = i < declaringType.GenericParameters.Count
                    ? declaringType.GenericParameters[i]
                    : new MutableGenericParameter("T" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), declaringType)
                    {
                        Position = i
                    };
                genericDeclaringType.GenericArguments.Add(parameter);
            }

            fieldReference = new MutableFieldReference(fieldDefinition.Name, fieldDefinition.FieldType, genericDeclaringType);
            return true;
        }

        private MutableTypeReference ResolveTypeToken(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            return ReadTypeReference(handle);
        }

        private object ResolveToken(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                case HandleKind.TypeReference:
                case HandleKind.TypeSpecification:
                    return ReadTypeReference(handle);
                case HandleKind.MethodDefinition:
                case HandleKind.MemberReference:
                    return ResolveMethodToken(token);
                case HandleKind.MethodSpecification:
                    return ResolveMethodToken(token);
                case HandleKind.FieldDefinition:
                    return ResolveFieldToken(token);
                default:
                    return null;
            }
        }

        private MutableMethodReference ResolveMethodSpecification(MethodSpecificationHandle handle)
        {
            if (_methodSpecCache.TryGetValue(handle, out var cached))
                return cached;

            var spec = _metadataReader.GetMethodSpecification(handle);
            var elementMethod = ResolveMethodHandle(spec.Method);
            if (elementMethod == null)
                return null;

            var genericArgs = spec.DecodeSignature(
                GetTypeProvider(),
                new GenericContext(elementMethod.DeclaringType, elementMethod));
            var instance = new MutableGenericInstanceMethod(elementMethod);
            foreach (var arg in genericArgs)
            {
                instance.GenericArguments.Add(arg);
            }

            _methodSpecCache[handle] = instance;
            return instance;
        }

        private MutableMethodReference ResolveMethodHandle(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                return ResolveMethodDefinitionReference((MethodDefinitionHandle)handle);
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                return ResolveMemberReference((MemberReferenceHandle)handle) as MutableMethodReference;
            }

            return null;
        }

        private MutableMethodReference ResolveMethodDefinitionReference(MethodDefinitionHandle handle)
        {
            if (_methodDefCache.TryGetValue(handle, out var method))
                return method;

            if (_methodDefRefCache.TryGetValue(handle, out var cached))
                return cached;

            var methodDef = _metadataReader.GetMethodDefinition(handle);
            var declaringType = ReadTypeReference(methodDef.GetDeclaringType());
            var methodName = _metadataReader.GetString(methodDef.Name);
            var tempOwner = new MutableMethodReference(methodName, null, declaringType);
            var signature = methodDef.DecodeSignature(GetTypeProvider(), new GenericContext(declaringType, tempOwner));
            var methodRef = CreateMethodReference(methodName, signature, declaringType);
            if (methodRef != null)
            {
                _methodDefRefCache[handle] = methodRef;
            }
            return methodRef;
        }

        private object ResolveMemberReference(MemberReferenceHandle handle)
        {
            if (_memberRefCache.TryGetValue(handle, out var cached))
                return cached;

            var memberRef = _metadataReader.GetMemberReference(handle);
            var name = _metadataReader.GetString(memberRef.Name);

            // A vararg call to a method of this module has the method itself as the parent.
            var parentMethod = memberRef.Parent.Kind == HandleKind.MethodDefinition
                ? (MethodDefinitionHandle)memberRef.Parent
                : default;
            var declaringType = parentMethod.IsNil
                ? ReadTypeReference(memberRef.Parent)
                : ReadTypeReference(_metadataReader.GetMethodDefinition(parentMethod).GetDeclaringType());

            object result;
            if (memberRef.GetKind() == MemberReferenceKind.Method)
            {
                var method = new MutableMethodReference(name, null, declaringType);
                var sig = memberRef.DecodeMethodSignature(
                    GetTypeProvider(),
                    new GenericContext(declaringType, method));

                method.ReturnType = sig.ReturnType;
                method.HasThis = sig.Header.IsInstance;
                ApplyVarArgs(method, sig);
                if (!parentMethod.IsNil)
                {
                    _varArgCalls.Add((method, parentMethod));
                }

                method.Parameters.Clear();
                method.GenericParameters.Clear();

                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                {
                    method.Parameters.Add(new MutableParameterDefinition($"param{i}", ParameterAttributes.None, sig.ParameterTypes[i])
                    {
                        Index = i
                    });
                }
                for (int i = 0; i < sig.GenericParameterCount; i++)
                {
                    method.GenericParameters.Add(new MutableGenericParameter($"T{i}", method)
                    {
                        Position = i
                    });
                }
                result = method;
            }
            else
            {
                var fieldType = memberRef.DecodeFieldSignature(GetTypeProvider(), null);
                var fieldDefinition = declaringType is MutableGenericInstanceType
                    ? null
                    : ResolveFieldDefinitionReference(name, declaringType);
                result = fieldDefinition ?? new MutableFieldReference(name, fieldType, declaringType);
            }

            _memberRefCache[handle] = result;
            return result;
        }

        private MutableFieldDefinition ResolveFieldDefinitionReference(string name, MutableTypeReference declaringType)
        {
            var typeDefinition = ResolveDeclaringTypeDefinition(declaringType);
            if (typeDefinition == null)
                return null;

            foreach (var field in typeDefinition.Fields)
            {
                if (field.Name == name)
                    return field;
            }

            return null;
        }

        private MutableTypeDefinition ResolveDeclaringTypeDefinition(MutableTypeReference declaringType)
        {
            if (declaringType == null)
                return null;

            if (declaringType is MutableTypeDefinition typeDefinition)
                return typeDefinition;

            if (declaringType is MutableGenericInstanceType genericInstance)
                return ResolveDeclaringTypeDefinition(genericInstance.ElementType);

            return _module?.GetType(declaringType.FullName);
        }

        private MutableInstruction GetInstructionAtOffset(MutableMethodBody body, int offset)
        {
            foreach (var instruction in body.Instructions)
            {
                if (instruction.Offset == offset)
                    return instruction;
            }
            return null;
        }

        private MutablePropertyDefinition ReadPropertyDefinition(PropertyDefinitionHandle handle, MutableTypeDefinition declaringType)
        {
            var propDef = _metadataReader.GetPropertyDefinition(handle);
            var name = _metadataReader.GetString(propDef.Name);
            var sig = propDef.DecodeSignature(GetTypeProvider(), null);

            var prop = new MutablePropertyDefinition(name, propDef.Attributes, sig.ReturnType)
            {
                DeclaringType = declaringType,
                MetadataToken = MetadataTokens.GetToken(handle)
            };

            if (sig.ParameterTypes.Length > 0)
            {
                prop.Parameters.Capacity = sig.ParameterTypes.Length;
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                {
                    prop.Parameters.Add(new MutableParameterDefinition($"param{i}", ParameterAttributes.None, sig.ParameterTypes[i])
                    {
                        Index = i,
                    });
                }
            }

            var accessors = propDef.GetAccessors();
            if (!accessors.Getter.IsNil && _methodDefCache.TryGetValue(accessors.Getter, out var getter))
            {
                prop.GetMethod = getter;
                getter.SemanticsAttributes |= MutableMethodSemanticsAttributes.Getter;
            }
            if (!accessors.Setter.IsNil && _methodDefCache.TryGetValue(accessors.Setter, out var setter))
            {
                prop.SetMethod = setter;
                setter.SemanticsAttributes |= MutableMethodSemanticsAttributes.Setter;
            }

            _propertyDefCache[handle] = prop;
            return prop;
        }

        private MutableEventDefinition ReadEventDefinition(EventDefinitionHandle handle, MutableTypeDefinition declaringType)
        {
            var evtDef = _metadataReader.GetEventDefinition(handle);
            var name = _metadataReader.GetString(evtDef.Name);
            var eventType = ReadTypeReference(evtDef.Type);

            var evt = new MutableEventDefinition(name, (EventAttributes)0, eventType)
            {
                DeclaringType = declaringType,
                MetadataToken = MetadataTokens.GetToken(handle)
            };

            var accessors = evtDef.GetAccessors();
            if (!accessors.Adder.IsNil && _methodDefCache.TryGetValue(accessors.Adder, out var adder))
            {
                evt.AddMethod = adder;
                adder.SemanticsAttributes |= MutableMethodSemanticsAttributes.AddOn;
            }
            if (!accessors.Remover.IsNil && _methodDefCache.TryGetValue(accessors.Remover, out var remover))
            {
                evt.RemoveMethod = remover;
                remover.SemanticsAttributes |= MutableMethodSemanticsAttributes.RemoveOn;
            }
            if (!accessors.Raiser.IsNil && _methodDefCache.TryGetValue(accessors.Raiser, out var raiser))
            {
                evt.InvokeMethod = raiser;
                raiser.SemanticsAttributes |= MutableMethodSemanticsAttributes.Fire;
            }

            _eventDefCache[handle] = evt;
            return evt;
        }

        private MutableGenericParameter ReadGenericParameter(GenericParameterHandle handle, object owner)
        {
            var gpDef = _metadataReader.GetGenericParameter(handle);
            var name = _metadataReader.GetString(gpDef.Name);

            var gp = new MutableGenericParameter(name, owner)
            {
                Position = gpDef.Index,
                GenericParameterAttributes = (GenericParameterAttributes)gpDef.Attributes
            };

            _genericParameterCache[handle] = gp;

            foreach (var constraintHandle in gpDef.GetConstraints())
            {
                var constraint = _metadataReader.GetGenericParameterConstraint(constraintHandle);
                var constraintType = ReadTypeReference(constraint.Type);
                if (constraintType != null)
                {
                    var parameterConstraint = new MutableGenericParameterConstraint(constraintType);
                    _constraintCache[constraintHandle] = parameterConstraint;
                    gp.Constraints.Add(parameterConstraint);
                }
            }

            return gp;
        }

        private MutableTypeReference ReadTypeReference(EntityHandle handle)
        {
            if (handle.IsNil)
                return null;

            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    var typeDefHandle = (TypeDefinitionHandle)handle;
                    return _typeDefCache.TryGetValue(typeDefHandle, out var typeDef) ? typeDef : null;

                case HandleKind.TypeReference:
                    var typeRefHandle = (TypeReferenceHandle)handle;
                    if (_typeRefCache.TryGetValue(typeRefHandle, out var cached))
                        return cached;

                    var typeRef = _metadataReader.GetTypeReference(typeRefHandle);
                    var ns = _metadataReader.GetString(typeRef.Namespace);
                    var name = _metadataReader.GetString(typeRef.Name);
                    var reference = new MutableTypeReference(ns, name, _module);
                    _typeRefCache[typeRefHandle] = reference;

                    // Resolve scope
                    if (typeRef.ResolutionScope.Kind == HandleKind.AssemblyReference)
                    {
                        var asmRefHandle = (AssemblyReferenceHandle)typeRef.ResolutionScope;
                        if (_asmRefCache.TryGetValue(asmRefHandle, out var asmRef))
                        {
                            reference.Scope = asmRef;
                        }
                    }
                    else if (typeRef.ResolutionScope.Kind == HandleKind.TypeReference)
                    {
                        reference.DeclaringType = ReadTypeReference((TypeReferenceHandle)typeRef.ResolutionScope);
                        reference.Namespace = string.Empty;
                    }
                    else if (typeRef.ResolutionScope.Kind == HandleKind.TypeDefinition)
                    {
                        reference.DeclaringType = ReadTypeReference((TypeDefinitionHandle)typeRef.ResolutionScope);
                        reference.Namespace = string.Empty;
                    }

                    return reference;

                case HandleKind.TypeSpecification:
                    var typeSpecHandle = (TypeSpecificationHandle)handle;
                    var typeSpec = _metadataReader.GetTypeSpecification(typeSpecHandle);
                    return typeSpec.DecodeSignature(GetTypeProvider(), null);

                default:
                    return null;
            }
        }

        private bool IsValueType(TypeDefinition typeDef)
        {
            if (typeDef.BaseType.IsNil)
                return false;

            var baseType = ReadTypeReference(typeDef.BaseType);
            if (baseType == null)
                return false;

            return baseType.FullName == "System.ValueType" || baseType.FullName == "System.Enum";
        }

        private bool IsEnum(TypeDefinition typeDef)
        {
            if (typeDef.BaseType.IsNil)
                return false;

            var baseType = ReadTypeReference(typeDef.BaseType);
            return baseType?.FullName == "System.Enum";
        }

        private object ReadConstant(Constant constant)
        {
            var reader = _metadataReader.GetBlobReader(constant.Value);

            switch (constant.TypeCode)
            {
                case ConstantTypeCode.Boolean: return reader.ReadBoolean();
                case ConstantTypeCode.Char: return reader.ReadChar();
                case ConstantTypeCode.SByte: return reader.ReadSByte();
                case ConstantTypeCode.Byte: return reader.ReadByte();
                case ConstantTypeCode.Int16: return reader.ReadInt16();
                case ConstantTypeCode.UInt16: return reader.ReadUInt16();
                case ConstantTypeCode.Int32: return reader.ReadInt32();
                case ConstantTypeCode.UInt32: return reader.ReadUInt32();
                case ConstantTypeCode.Int64: return reader.ReadInt64();
                case ConstantTypeCode.UInt64: return reader.ReadUInt64();
                case ConstantTypeCode.Single: return reader.ReadSingle();
                case ConstantTypeCode.Double: return reader.ReadDouble();
                case ConstantTypeCode.String: return reader.ReadUTF16(reader.Length);
                case ConstantTypeCode.NullReference: return null;
                default: return null;
            }
        }

        private void ReadCustomAttributes()
        {
            var provider = new MutableAttributeTypeProvider(this);
            foreach (var handle in _metadataReader.CustomAttributes)
            {
                try
                {
                    var ca = _metadataReader.GetCustomAttribute(handle);
                    var attr = CreateCustomAttribute(ca, provider);
                    if (attr == null)
                        continue;

                    var blob = _metadataReader.GetBlobBytes(ca.Value);
                    foreach (var named in attr.Fields)
                    {
                        named.Argument.IsBoxed = IsBoxedNamedArgument(blob, 0x53, named.Name);
                    }

                    foreach (var named in attr.Properties)
                    {
                        named.Argument.IsBoxed = IsBoxedNamedArgument(blob, 0x54, named.Name);
                    }

                    attr.CaptureOriginalValue(blob);
                    AddCustomAttributeToParent(ca.Parent, attr);
                }
                catch
                {
                    // Skip attributes that fail to decode
                }
            }
        }

        /// <summary>
        /// The decoder does not report that a field or property is declared as object,
        /// so look for the encoding "kind, ELEMENT_TYPE_BOXED, name" in the value.
        /// </summary>
        private static bool IsBoxedNamedArgument(byte[] blob, byte kind, string name)
        {
            var text = System.Text.Encoding.UTF8.GetBytes(name);
            var builder = new BlobBuilder();
            builder.WriteByte(kind);
            builder.WriteByte(0x51);
            builder.WriteCompressedInteger(text.Length);
            builder.WriteBytes(text);
            var pattern = builder.ToArray();

            for (int start = 0; start + pattern.Length <= blob.Length; start++)
            {
                int i = 0;
                while (i < pattern.Length && blob[start + i] == pattern[i])
                    i++;

                if (i == pattern.Length)
                    return true;
            }

            return false;
        }

        private MutableCustomAttribute CreateCustomAttribute(CustomAttribute attribute, MutableAttributeTypeProvider provider)
        {
            var ctor = ResolveAttributeConstructor(attribute.Constructor, out var attrType);
            if (ctor == null || attrType == null)
                return null;

            var result = new MutableCustomAttribute(ctor);

            try
            {
                var value = attribute.DecodeValue(provider);
                foreach (var arg in value.FixedArguments)
                {
                    result.ConstructorArguments.Add(ConvertTypedArgument(arg));
                }

                foreach (var named in value.NamedArguments)
                {
                    var converted = ConvertTypedArgument(
                        new CustomAttributeTypedArgument<MutableTypeReference>(named.Type, named.Value));
                    var namedArg = new MutableCustomAttributeNamedArgument(named.Name, converted,
                        named.Kind == CustomAttributeNamedArgumentKind.Field);
                    if (named.Kind == CustomAttributeNamedArgumentKind.Field)
                        result.Fields.Add(namedArg);
                    else
                        result.Properties.Add(namedArg);
                }
            }
            catch
            {
                // Best-effort decoding only
                result.IsUndecoded = true;
            }

            return result;
        }

        private void AddCustomAttributeToParent(EntityHandle parent, MutableCustomAttribute attr)
        {
            switch (parent.Kind)
            {
                case HandleKind.AssemblyDefinition:
                    _assembly.CustomAttributes.Add(attr);
                    break;
                case HandleKind.ModuleDefinition:
                    _module.CustomAttributes.Add(attr);
                    if (attr.AttributeTypeName == typeof(ObfuscateAssemblyAttribute).FullName)
                    {
                        bool exists = false;
                        for (int i = 0; i < _assembly.CustomAttributes.Count; i++)
                        {
                            if (_assembly.CustomAttributes[i].AttributeTypeName == attr.AttributeTypeName)
                            {
                                exists = true;
                                break;
                            }
                        }
                        if (!exists)
                            _assembly.CustomAttributes.Add(attr);
                    }
                    break;
                case HandleKind.TypeDefinition:
                    if (_typeDefCache.TryGetValue((TypeDefinitionHandle)parent, out var type))
                        type.CustomAttributes.Add(attr);
                    break;
                case HandleKind.MethodDefinition:
                    if (_methodDefCache.TryGetValue((MethodDefinitionHandle)parent, out var method))
                        method.CustomAttributes.Add(attr);
                    break;
                case HandleKind.FieldDefinition:
                    if (_fieldDefCache.TryGetValue((FieldDefinitionHandle)parent, out var field))
                        field.CustomAttributes.Add(attr);
                    break;
                case HandleKind.PropertyDefinition:
                    if (_propertyDefCache.TryGetValue((PropertyDefinitionHandle)parent, out var prop))
                        prop.CustomAttributes.Add(attr);
                    break;
                case HandleKind.EventDefinition:
                    if (_eventDefCache.TryGetValue((EventDefinitionHandle)parent, out var evt))
                        evt.CustomAttributes.Add(attr);
                    break;
                case HandleKind.Parameter:
                    if (_parameterDefCache.TryGetValue((ParameterHandle)parent, out var param))
                        param.CustomAttributes.Add(attr);
                    break;
                case HandleKind.GenericParameter:
                    if (_genericParameterCache.TryGetValue((GenericParameterHandle)parent, out var genericParam))
                        genericParam.CustomAttributes.Add(attr);
                    break;
                case HandleKind.InterfaceImplementation:
                    if (_interfaceImplementationCache.TryGetValue((InterfaceImplementationHandle)parent, out var implementation))
                        implementation.CustomAttributes.Add(attr);
                    break;
                case HandleKind.GenericParameterConstraint:
                    if (_constraintCache.TryGetValue((GenericParameterConstraintHandle)parent, out var parameterConstraint))
                        parameterConstraint.CustomAttributes.Add(attr);
                    break;
            }
        }

        private MutableMethodReference ResolveAttributeConstructor(EntityHandle constructor, out MutableTypeReference attributeType)
        {
            attributeType = null;
            switch (constructor.Kind)
            {
                case HandleKind.MethodDefinition:
                    {
                        var handle = (MethodDefinitionHandle)constructor;
                        if (_methodDefCache.TryGetValue(handle, out var method))
                        {
                            attributeType = method.DeclaringType;
                            return method;
                        }

                        var def = _metadataReader.GetMethodDefinition(handle);
                        attributeType = ReadTypeReference(def.GetDeclaringType());
                        var sig = def.DecodeSignature(GetTypeProvider(), null);
                        return CreateMethodReference(_metadataReader.GetString(def.Name), sig, attributeType);
                    }
                case HandleKind.MemberReference:
                    {
                        var memberRef = _metadataReader.GetMemberReference((MemberReferenceHandle)constructor);
                        attributeType = ReadTypeReference(memberRef.Parent);
                        var sig = memberRef.DecodeMethodSignature(GetTypeProvider(), null);
                        return CreateMethodReference(_metadataReader.GetString(memberRef.Name), sig, attributeType);
                    }
                case HandleKind.MethodSpecification:
                    {
                        var spec = _metadataReader.GetMethodSpecification((MethodSpecificationHandle)constructor);
                        return ResolveAttributeConstructor(spec.Method, out attributeType);
                    }
                default:
                    return null;
            }
        }

        private static void ApplyVarArgs(MutableMethodReference method, MethodSignature<MutableTypeReference> sig)
        {
            if (sig.Header.CallingConvention != SignatureCallingConvention.VarArgs)
                return;

            method.CallingConvention = MutableCallingConvention.VarArg;
            if (sig.RequiredParameterCount < sig.ParameterTypes.Length)
            {
                method.SentinelIndex = sig.RequiredParameterCount;
            }
        }

        private static MutableMethodReference CreateMethodReference(string name, MethodSignature<MutableTypeReference> sig, MutableTypeReference declaringType)
        {
            if (declaringType == null)
                return null;

            var method = new MutableMethodReference(name, sig.ReturnType, declaringType)
            {
                HasThis = sig.Header.IsInstance
            };
            ApplyVarArgs(method, sig);

            for (int i = 0; i < sig.ParameterTypes.Length; i++)
            {
                method.Parameters.Add(new MutableParameterDefinition($"param{i}", ParameterAttributes.None, sig.ParameterTypes[i])
                {
                    Index = i
                });
            }

            for (int i = 0; i < sig.GenericParameterCount; i++)
            {
                method.GenericParameters.Add(new MutableGenericParameter($"M{i}", method)
                {
                    Position = i
                });
            }

            return method;
        }

        private static MutableCustomAttributeArgument ConvertTypedArgument(CustomAttributeTypedArgument<MutableTypeReference> arg)
        {
            var value = ConvertTypedValue(arg.Value);
            var type = arg.Type;
            if (type == null || string.IsNullOrEmpty(type.FullName))
            {
                type = InferCustomAttributeArgumentType(value);
            }

            return new MutableCustomAttributeArgument(type, value);
        }

        private static MutableCustomAttributeArgument ConvertTypedArgument(object arg)
        {
            if (arg is CustomAttributeTypedArgument<MutableTypeReference> typed)
                return ConvertTypedArgument(typed);

            if (arg is CustomAttributeTypedArgument<object> typedObj)
            {
                var value = ConvertTypedValue(typedObj.Value);
                var type = typedObj.Type as MutableTypeReference;
                if (type == null || string.IsNullOrEmpty(type.FullName))
                {
                    type = InferCustomAttributeArgumentType(value);
                }

                return new MutableCustomAttributeArgument(type, value);
            }

            var convertedArg = ConvertTypedValue(arg);
            if (!ReferenceEquals(convertedArg, arg))
            {
                return new MutableCustomAttributeArgument(
                    InferCustomAttributeArgumentType(convertedArg),
                    convertedArg);
            }

            if (arg != null)
            {
                var argType = arg.GetType();
                var typeProp = argType.GetProperty("Type");
                var valueProp = argType.GetProperty("Value");
                if (typeProp != null && valueProp != null)
                {
                    var typeValue = typeProp.GetValue(arg) as MutableTypeReference;
                    var value = valueProp.GetValue(arg);
                    var convertedValue = ConvertTypedValue(value);
                    if (typeValue == null || string.IsNullOrEmpty(typeValue.FullName))
                    {
                        typeValue = InferCustomAttributeArgumentType(convertedValue);
                    }

                    return new MutableCustomAttributeArgument(typeValue, convertedValue);
                }
            }

            return new MutableCustomAttributeArgument(null, arg);
        }

        private static object ConvertTypedValue(object value)
        {
            if (value is ImmutableArray<CustomAttributeTypedArgument<MutableTypeReference>> array)
            {
                var list = new List<MutableCustomAttributeArgument>(array.Length);
                foreach (var item in array)
                {
                    list.Add(ConvertTypedArgument(item));
                }
                return list;
            }

            if (value is ImmutableArray<object> objArray)
            {
                var list = new List<MutableCustomAttributeArgument>(objArray.Length);
                foreach (var item in objArray)
                {
                    list.Add(ConvertTypedArgument(item));
                }
                return list;
            }

            if (value != null &&
                value.GetType().FullName?.StartsWith("System.Collections.Immutable.ImmutableArray`1", StringComparison.Ordinal) == true)
            {
                var lengthProperty = value.GetType().GetProperty("Length");
                var itemProperty = value.GetType().GetProperty("Item");
                if (lengthProperty?.GetValue(value) is not int length || itemProperty == null)
                    return value;

                var list = new List<MutableCustomAttributeArgument>();
                for (var i = 0; i < length; i++)
                {
                    var item = itemProperty.GetValue(value, new object[] { i });
                    list.Add(ConvertTypedArgument(item));
                }

                return list;
            }

            return value;
        }

        private static MutableTypeReference InferCustomAttributeArgumentType(object value)
        {
            if (value is MutableTypeReference typeReference)
                return new MutableTypeReference("System", "Type", typeReference.Module);

            return InferCustomAttributeArrayType(value);
        }

        private static MutableTypeReference InferCustomAttributeArrayType(object value)
        {
            if (value is not IList<MutableCustomAttributeArgument> list)
                return null;

            MutableTypeReference elementType = null;
            foreach (var item in list)
            {
                if (item?.Type == null)
                    continue;

                elementType = item.Type;
                break;
            }

            return elementType == null ? null : new MutableArrayType(elementType);
        }

        private sealed class MutableAttributeTypeProvider : ICustomAttributeTypeProvider<MutableTypeReference>
        {
            private readonly MutableAssemblyReader _reader;

            public MutableAttributeTypeProvider(MutableAssemblyReader reader)
            {
                _reader = reader;
            }

            public MutableTypeReference GetPrimitiveType(PrimitiveTypeCode typeCode)
            {
                var typeSystem = _reader._module.TypeSystem;
                if (typeSystem == null)
                {
                    return typeCode switch
                    {
                        PrimitiveTypeCode.Void => new MutableTypeReference("System", "Void", _reader._module),
                        PrimitiveTypeCode.Boolean => new MutableTypeReference("System", "Boolean", _reader._module),
                        PrimitiveTypeCode.Char => new MutableTypeReference("System", "Char", _reader._module),
                        PrimitiveTypeCode.SByte => new MutableTypeReference("System", "SByte", _reader._module),
                        PrimitiveTypeCode.Byte => new MutableTypeReference("System", "Byte", _reader._module),
                        PrimitiveTypeCode.Int16 => new MutableTypeReference("System", "Int16", _reader._module),
                        PrimitiveTypeCode.UInt16 => new MutableTypeReference("System", "UInt16", _reader._module),
                        PrimitiveTypeCode.Int32 => new MutableTypeReference("System", "Int32", _reader._module),
                        PrimitiveTypeCode.UInt32 => new MutableTypeReference("System", "UInt32", _reader._module),
                        PrimitiveTypeCode.Int64 => new MutableTypeReference("System", "Int64", _reader._module),
                        PrimitiveTypeCode.UInt64 => new MutableTypeReference("System", "UInt64", _reader._module),
                        PrimitiveTypeCode.Single => new MutableTypeReference("System", "Single", _reader._module),
                        PrimitiveTypeCode.Double => new MutableTypeReference("System", "Double", _reader._module),
                        PrimitiveTypeCode.IntPtr => new MutableTypeReference("System", "IntPtr", _reader._module),
                        PrimitiveTypeCode.UIntPtr => new MutableTypeReference("System", "UIntPtr", _reader._module),
                        PrimitiveTypeCode.String => new MutableTypeReference("System", "String", _reader._module),
                        PrimitiveTypeCode.Object => new MutableTypeReference("System", "Object", _reader._module),
                        PrimitiveTypeCode.TypedReference => new MutableTypeReference("System", "TypedReference", _reader._module),
                        _ => new MutableTypeReference("System", "Object", _reader._module)
                    };
                }

                return typeCode switch
                {
                    PrimitiveTypeCode.Void => typeSystem.Void,
                    PrimitiveTypeCode.Boolean => typeSystem.Boolean,
                    PrimitiveTypeCode.Char => typeSystem.Char,
                    PrimitiveTypeCode.SByte => typeSystem.SByte,
                    PrimitiveTypeCode.Byte => typeSystem.Byte,
                    PrimitiveTypeCode.Int16 => typeSystem.Int16,
                    PrimitiveTypeCode.UInt16 => typeSystem.UInt16,
                    PrimitiveTypeCode.Int32 => typeSystem.Int32,
                    PrimitiveTypeCode.UInt32 => typeSystem.UInt32,
                    PrimitiveTypeCode.Int64 => typeSystem.Int64,
                    PrimitiveTypeCode.UInt64 => typeSystem.UInt64,
                    PrimitiveTypeCode.Single => typeSystem.Single,
                    PrimitiveTypeCode.Double => typeSystem.Double,
                    PrimitiveTypeCode.IntPtr => typeSystem.IntPtr,
                    PrimitiveTypeCode.UIntPtr => typeSystem.UIntPtr,
                    PrimitiveTypeCode.String => typeSystem.String,
                    PrimitiveTypeCode.Object => typeSystem.Object,
                    PrimitiveTypeCode.TypedReference => typeSystem.TypedReference,
                    _ => typeSystem.Object
                };
            }

            public MutableTypeReference GetSystemType()
            {
                // Only the name matters here. Importing typeof(Type) would add a reference to the
                // runtime executing this code to the module being read.
                return new MutableTypeReference("System", "Type", _reader._module);
            }

            public MutableTypeReference GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            {
                var result = _reader.ReadTypeReference(handle);
                // rawTypeKind 0x11 = ELEMENT_TYPE_VALUETYPE, 0x12 = ELEMENT_TYPE_CLASS.
                // When explicitly present in the signature (non-zero), it is authoritative.
                if (rawTypeKind != 0 && result != null)
                    result.IsValueType = rawTypeKind == 0x11;
                return result;
            }

            public MutableTypeReference GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            {
                var result = _reader.ReadTypeReference(handle);
                if (rawTypeKind != 0 && result != null)
                    result.IsValueType = rawTypeKind == 0x11;
                return result;
            }

            public MutableTypeReference GetSZArrayType(MutableTypeReference elementType)
            {
                return new MutableArrayType(elementType);
            }

            public MutableTypeReference GetTypeFromSerializedName(string name)
            {
                return _reader.ParseSerializedTypeName(name);
            }

            public PrimitiveTypeCode GetUnderlyingEnumType(MutableTypeReference type)
            {
                // Enums of this module and of the core library can be inspected; others are assumed to
                // be Int32. A wrong assumption leaves the attribute undecoded, and it is then written
                // back unchanged.
                var name = type?.FullName;
                foreach (var candidate in _reader._typeDefCache.Values)
                {
                    if (!candidate.IsEnum || candidate.FullName != name)
                        continue;

                    var underlying = candidate.Fields.Find(f => !f.IsStatic)?.FieldType?.FullName;
                    if (underlying != null && underlying.StartsWith("System.", StringComparison.Ordinal) &&
                        Enum.TryParse(underlying.Substring("System.".Length), out PrimitiveTypeCode code))
                    {
                        return code;
                    }
                }

                // The runtime's own core library has the framework's enums, such as EventKeywords.
                // This only looks the type up; it adds nothing to the module being read.
                var known = name == null ? null : typeof(object).Assembly.GetType(name.Replace('/', '+'));
                if (known != null && known.IsEnum &&
                    Enum.TryParse(Enum.GetUnderlyingType(known).Name, out PrimitiveTypeCode knownCode))
                {
                    return knownCode;
                }

                return PrimitiveTypeCode.Int32;
            }

            public bool IsSystemType(MutableTypeReference type)
            {
                return type?.FullName == "System.Type";
            }

            public MutableTypeReference GetEnumType(MutableTypeReference underlyingType, MutableTypeReference type)
            {
                return type;
            }

            public MutableTypeReference GetGenericInstantiation(MutableTypeReference genericType, ImmutableArray<MutableTypeReference> typeArguments)
            {
                if (typeArguments.IsDefaultOrEmpty)
                    return genericType;

                var instance = new MutableGenericInstanceType(genericType);
                foreach (var arg in typeArguments)
                {
                    instance.GenericArguments.Add(arg);
                }
                return instance;
            }
        }

        private MutableTypeReference ParseSerializedTypeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            var typeName = name;
            var commaIndex = IndexOfTopLevelComma(typeName);
            var assemblyName = commaIndex >= 0 ? typeName.Substring(commaIndex + 1).Trim() : null;
            if (commaIndex >= 0)
                typeName = typeName.Substring(0, commaIndex);

            if (typeName.EndsWith("[]", StringComparison.Ordinal))
            {
                var element = ParseSerializedTypeName(typeName.Substring(0, typeName.Length - 2));
                return element == null ? null : new MutableArrayType(element);
            }

            if (typeName.EndsWith("&", StringComparison.Ordinal))
            {
                var element = ParseSerializedTypeName(typeName.Substring(0, typeName.Length - 1));
                return element == null ? null : new MutableByReferenceType(element);
            }

            if (typeName.EndsWith("*", StringComparison.Ordinal))
            {
                var element = ParseSerializedTypeName(typeName.Substring(0, typeName.Length - 1));
                return element == null ? null : new MutablePointerType(element);
            }

            var nestedParts = SplitNestedTypeName(typeName);
            var rootPart = nestedParts[0];
            var lastDot = LastIndexOfNamespaceSeparator(rootPart);
            var ns = lastDot >= 0 ? rootPart.Substring(0, lastDot) : string.Empty;
            var rootName = lastDot >= 0 ? rootPart.Substring(lastDot + 1) : rootPart;

            MutableTypeReference current = new MutableTypeReference(ns, rootName, _module);
            if (!string.IsNullOrEmpty(assemblyName))
            {
                current.Scope = CreateAssemblyNameReference(assemblyName);
            }

            for (int i = 1; i < nestedParts.Length; i++)
            {
                var nested = new MutableTypeReference(string.Empty, nestedParts[i], _module)
                {
                    DeclaringType = current
                };
                current = nested;
            }

            return current;
        }

        private static int IndexOfTopLevelComma(string value)
        {
            var bracketDepth = 0;
            for (var i = 0; i < value.Length; i++)
            {
                switch (value[i])
                {
                    case '[':
                        bracketDepth++;
                        break;
                    case ']':
                        if (bracketDepth > 0)
                            bracketDepth--;
                        break;
                    case ',' when bracketDepth == 0:
                        return i;
                }
            }

            return -1;
        }

        private static string[] SplitNestedTypeName(string typeName)
        {
            var parts = new List<string>();
            var bracketDepth = 0;
            var start = 0;
            for (var i = 0; i < typeName.Length; i++)
            {
                switch (typeName[i])
                {
                    case '[':
                        bracketDepth++;
                        break;
                    case ']':
                        if (bracketDepth > 0)
                            bracketDepth--;
                        break;
                    case '+':
                    case '/':
                        if (bracketDepth == 0)
                        {
                            parts.Add(typeName.Substring(start, i - start));
                            start = i + 1;
                        }
                        break;
                }
            }

            parts.Add(typeName.Substring(start));
            return parts.ToArray();
        }

        private static int LastIndexOfNamespaceSeparator(string typeName)
        {
            var genericStart = typeName.IndexOf('[');
            var searchLength = genericStart >= 0 ? genericStart : typeName.Length;
            return typeName.LastIndexOf('.', searchLength - 1, searchLength);
        }

        private static MutableAssemblyNameReference CreateAssemblyNameReference(string assemblyName)
        {
            try
            {
                var parsed = new AssemblyName(assemblyName);
                return new MutableAssemblyNameReference(parsed.Name, parsed.Version)
                {
                    Culture = parsed.CultureName,
                    PublicKeyToken = parsed.GetPublicKeyToken(),
                    Attributes = parsed.Flags
                };
            }
            catch
            {
                return new MutableAssemblyNameReference(assemblyName, null);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            CloseSymbols();
            _peReader?.Dispose();
        }
    }

    /// <summary>
    /// Opcode lookup table optimized for fast single-byte opcode lookup.
    /// </summary>
    internal static class MutableOpCodeLookup
    {
        // Single-byte opcodes (0x00-0xFF) - direct array indexing for O(1) lookup
        private static readonly MutableOpCode[] _singleByteOpCodes = new MutableOpCode[256];

        // Two-byte opcodes (0xFExx) - dictionary for less frequent lookups
        private static readonly Dictionary<byte, MutableOpCode> _twoByteOpCodes = new Dictionary<byte, MutableOpCode>();

        static MutableOpCodeLookup()
        {
            // Register all opcodes
            var fields = typeof(MutableOpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
            foreach (var field in fields)
            {
                if (field.FieldType == typeof(MutableOpCode))
                {
                    var opCode = (MutableOpCode)field.GetValue(null);
                    short value = opCode.Value;

                    if ((value & 0xFF00) == 0xFE00)
                    {
                        // Two-byte opcode (0xFE prefix)
                        _twoByteOpCodes[(byte)(value & 0xFF)] = opCode;
                    }
                    else if (value >= 0 && value <= 255)
                    {
                        // Single-byte opcode
                        _singleByteOpCodes[value] = opCode;
                    }
                }
            }
        }

        /// <summary>
        /// Fast lookup for single-byte opcodes (0x00-0xFF).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static MutableOpCode GetSingleByteOpCode(byte value)
        {
            var opCode = _singleByteOpCodes[value];
            return opCode.Name != null ? opCode : MutableOpCodes.Nop;
        }

        /// <summary>
        /// Lookup for two-byte opcodes (0xFExx).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static MutableOpCode GetTwoByteOpCode(byte secondByte)
        {
            return _twoByteOpCodes.TryGetValue(secondByte, out var opCode) ? opCode : MutableOpCodes.Nop;
        }

        /// <summary>
        /// General lookup (for compatibility).
        /// </summary>
        public static MutableOpCode GetOpCode(short value)
        {
            if ((value & 0xFF00) == 0xFE00)
                return GetTwoByteOpCode((byte)(value & 0xFF));

            if (value >= 0 && value <= 255)
                return GetSingleByteOpCode((byte)value);

            return MutableOpCodes.Nop; // Fallback
        }
    }

    internal readonly struct GenericContext
    {
        public GenericContext(object typeOwner, object methodOwner)
        {
            TypeOwner = typeOwner;
            MethodOwner = methodOwner;
        }

        public object TypeOwner { get; }
        public object MethodOwner { get; }
    }

    /// <summary>
    /// Type provider for decoding signatures.
    /// </summary>
    internal class TypeProvider : ISignatureTypeProvider<MutableTypeReference, object>
    {
        private readonly MutableModuleDefinition _module;
        private readonly MetadataReader _reader;
        private readonly Dictionary<AssemblyReferenceHandle, MutableAssemblyNameReference> _asmRefCache;
        private readonly Func<EntityHandle, MutableTypeReference> _typeResolver;

        public TypeProvider(MutableModuleDefinition module, MetadataReader reader,
            Dictionary<AssemblyReferenceHandle, MutableAssemblyNameReference> asmRefCache,
            Func<EntityHandle, MutableTypeReference> typeResolver)
        {
            _module = module;
            _reader = reader;
            _asmRefCache = asmRefCache;
            _typeResolver = typeResolver;
        }

        public MutableTypeReference GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            if (_module.TypeSystem == null)
            {
                // TypeSystem not initialized yet - create temporary reference
                var (ns, name) = GetPrimitiveTypeName(typeCode);
                return new MutableTypeReference(ns, name, _module) { IsValueType = typeCode != PrimitiveTypeCode.String && typeCode != PrimitiveTypeCode.Object };
            }

            switch (typeCode)
            {
                case PrimitiveTypeCode.Void: return _module.TypeSystem.Void;
                case PrimitiveTypeCode.Boolean: return _module.TypeSystem.Boolean;
                case PrimitiveTypeCode.Char: return _module.TypeSystem.Char;
                case PrimitiveTypeCode.SByte: return _module.TypeSystem.SByte;
                case PrimitiveTypeCode.Byte: return _module.TypeSystem.Byte;
                case PrimitiveTypeCode.Int16: return _module.TypeSystem.Int16;
                case PrimitiveTypeCode.UInt16: return _module.TypeSystem.UInt16;
                case PrimitiveTypeCode.Int32: return _module.TypeSystem.Int32;
                case PrimitiveTypeCode.UInt32: return _module.TypeSystem.UInt32;
                case PrimitiveTypeCode.Int64: return _module.TypeSystem.Int64;
                case PrimitiveTypeCode.UInt64: return _module.TypeSystem.UInt64;
                case PrimitiveTypeCode.Single: return _module.TypeSystem.Single;
                case PrimitiveTypeCode.Double: return _module.TypeSystem.Double;
                case PrimitiveTypeCode.IntPtr: return _module.TypeSystem.IntPtr;
                case PrimitiveTypeCode.UIntPtr: return _module.TypeSystem.UIntPtr;
                case PrimitiveTypeCode.String: return _module.TypeSystem.String;
                case PrimitiveTypeCode.Object: return _module.TypeSystem.Object;
                case PrimitiveTypeCode.TypedReference: return _module.TypeSystem.TypedReference;
                default:
                    var (ns2, name2) = GetPrimitiveTypeName(typeCode);
                    return new MutableTypeReference(ns2, name2, _module);
            }
        }

        private (string ns, string name) GetPrimitiveTypeName(PrimitiveTypeCode typeCode)
        {
            return typeCode switch
            {
                PrimitiveTypeCode.Void => ("System", "Void"),
                PrimitiveTypeCode.Boolean => ("System", "Boolean"),
                PrimitiveTypeCode.Char => ("System", "Char"),
                PrimitiveTypeCode.SByte => ("System", "SByte"),
                PrimitiveTypeCode.Byte => ("System", "Byte"),
                PrimitiveTypeCode.Int16 => ("System", "Int16"),
                PrimitiveTypeCode.UInt16 => ("System", "UInt16"),
                PrimitiveTypeCode.Int32 => ("System", "Int32"),
                PrimitiveTypeCode.UInt32 => ("System", "UInt32"),
                PrimitiveTypeCode.Int64 => ("System", "Int64"),
                PrimitiveTypeCode.UInt64 => ("System", "UInt64"),
                PrimitiveTypeCode.Single => ("System", "Single"),
                PrimitiveTypeCode.Double => ("System", "Double"),
                PrimitiveTypeCode.IntPtr => ("System", "IntPtr"),
                PrimitiveTypeCode.UIntPtr => ("System", "UIntPtr"),
                PrimitiveTypeCode.String => ("System", "String"),
                PrimitiveTypeCode.Object => ("System", "Object"),
                PrimitiveTypeCode.TypedReference => ("System", "TypedReference"),
                _ => ("System", "Object")
            };
        }

        public MutableTypeReference GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var typeDef = reader.GetTypeDefinition(handle);
            if (typeDef.IsNested && _typeResolver != null)
            {
                var resolved = _typeResolver(handle);
                if (resolved != null)
                {
                    if (rawTypeKind != 0)
                        resolved.IsValueType = rawTypeKind == 0x11;
                    return resolved;
                }
            }

            return CreateFromTypeDefinition(handle, rawTypeKind == 0x11);
        }

        public MutableTypeReference GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var typeRef = reader.GetTypeReference(handle);
            bool isNestedReference =
                typeRef.ResolutionScope.Kind == HandleKind.TypeReference ||
                typeRef.ResolutionScope.Kind == HandleKind.TypeDefinition;

            if (isNestedReference && _typeResolver != null)
            {
                var resolved = _typeResolver(handle);
                if (resolved != null)
                {
                    if (rawTypeKind != 0)
                        resolved.IsValueType = rawTypeKind == 0x11;
                    return resolved;
                }
            }

            return CreateFromTypeReference(handle, rawTypeKind == 0x11);
        }

        public MutableTypeReference GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            var typeSpec = reader.GetTypeSpecification(handle);
            return typeSpec.DecodeSignature(this, genericContext);
        }

        public MutableTypeReference GetSZArrayType(MutableTypeReference elementType) => new MutableArrayType(elementType);
        public MutableTypeReference GetArrayType(MutableTypeReference elementType, ArrayShape shape) =>
            new MutableArrayType(elementType, shape.Rank)
            {
                HasShape = true,
                Sizes = shape.Sizes,
                LowerBounds = shape.LowerBounds
            };
        public MutableTypeReference GetByReferenceType(MutableTypeReference elementType) => new MutableByReferenceType(elementType);
        public MutableTypeReference GetPointerType(MutableTypeReference elementType) => new MutablePointerType(elementType);

        public MutableTypeReference GetGenericInstantiation(MutableTypeReference genericType, System.Collections.Immutable.ImmutableArray<MutableTypeReference> typeArguments)
        {
            var instance = new MutableGenericInstanceType(genericType, typeArguments.Length);
            for (int i = 0; i < typeArguments.Length; i++)
            {
                instance.GenericArguments.Add(typeArguments[i]);
            }
            return instance;
        }

        public MutableTypeReference GetGenericTypeParameter(object genericContext, int index)
        {
            object owner = genericContext is GenericContext ctx ? ctx.TypeOwner : genericContext;
            return new MutableGenericParameter($"T{index}", owner) { Position = index };
        }

        public MutableTypeReference GetGenericMethodParameter(object genericContext, int index)
        {
            object owner = genericContext is GenericContext ctx ? ctx.MethodOwner : genericContext;
            return new MutableGenericParameter($"M{index}", owner)
            {
                Position = index,
                IsMethodParameter = true
            };
        }

        public MutableTypeReference GetFunctionPointerType(MethodSignature<MutableTypeReference> signature)
        {
            return new MutableFunctionPointerType(CreateCallSite(signature), _module);
        }

        internal static MutableCallSite CreateCallSite(MethodSignature<MutableTypeReference> signature)
        {
            var callSite = new MutableCallSite(signature.ReturnType)
            {
                CallingConvention = signature.Header.CallingConvention,
                HasThis = signature.Header.IsInstance,
                ExplicitThis = signature.Header.HasExplicitThis
            };
            callSite.ParameterTypes.AddRange(signature.ParameterTypes);
            if (signature.RequiredParameterCount < signature.ParameterTypes.Length)
            {
                callSite.SentinelIndex = signature.RequiredParameterCount;
            }

            return callSite;
        }

        public MutableTypeReference GetModifiedType(MutableTypeReference modifier, MutableTypeReference unmodifiedType, bool isRequired)
        {
            return new MutableModifiedType(modifier, unmodifiedType, isRequired);
        }

        public MutableTypeReference GetPinnedType(MutableTypeReference elementType)
        {
            return new MutablePinnedType(elementType);
        }

        private MutableTypeReference CreateFromTypeDefinition(TypeDefinitionHandle handle, bool isValueType)
        {
            var typeDef = _reader.GetTypeDefinition(handle);
            var ns = _reader.GetString(typeDef.Namespace);
            var name = _reader.GetString(typeDef.Name);

            var result = new MutableTypeReference(ns, name, _module)
            {
                IsValueType = isValueType
            };

            if (typeDef.IsNested)
            {
                result.DeclaringType = CreateFromTypeDefinition(typeDef.GetDeclaringType(), false);
                result.Namespace = string.Empty;
            }

            return result;
        }

        private MutableTypeReference CreateFromTypeReference(TypeReferenceHandle handle, bool isValueType)
        {
            var typeRef = _reader.GetTypeReference(handle);
            var ns = _reader.GetString(typeRef.Namespace);
            var name = _reader.GetString(typeRef.Name);

            var result = new MutableTypeReference(ns, name, _module)
            {
                IsValueType = isValueType
            };

            if (typeRef.ResolutionScope.Kind == HandleKind.AssemblyReference)
            {
                var asmRefHandle = (AssemblyReferenceHandle)typeRef.ResolutionScope;
                if (_asmRefCache.TryGetValue(asmRefHandle, out var asmRef))
                {
                    result.Scope = asmRef;
                }
            }
            else if (typeRef.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                result.DeclaringType = CreateFromTypeReference((TypeReferenceHandle)typeRef.ResolutionScope, false);
                result.Namespace = string.Empty;
            }
            else if (typeRef.ResolutionScope.Kind == HandleKind.TypeDefinition)
            {
                result.DeclaringType = CreateFromTypeDefinition((TypeDefinitionHandle)typeRef.ResolutionScope, false);
                result.Namespace = string.Empty;
            }

            return result;
        }
    }
}
