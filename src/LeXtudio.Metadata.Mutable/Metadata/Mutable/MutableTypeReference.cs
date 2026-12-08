using System;
using System.Collections.Generic;
using LeXtudio.Metadata.Abstractions;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Represents a type reference in the mutable object model.
    /// This replaces the legacy Cecil TypeReference.
    /// </summary>
    public class MutableTypeReference : IType
    {
        protected string _cachedFullName;
        private string _originalFullName;
        private bool _originalFullNameCaptured;

        /// <summary>
        /// Creates a new type reference.
        /// </summary>
        public MutableTypeReference(string @namespace, string name, MutableModuleDefinition module)
        {
            Namespace = @namespace;
            Name = name;
            Module = module;
        }

        private string _namespace;
        private string _name;

        /// <summary>
        /// The namespace of the type.
        /// </summary>
        public string Namespace
        {
            get => _namespace;
            set
            {
                if (_namespace != value)
                {
                    _namespace = value;
                    _cachedFullName = null;
                    OnRenamed();
                }
            }
        }

        /// <summary>
        /// The name of the type.
        /// </summary>
        public string Name
        {
            get => _name;
            set
            {
                if (_name != value)
                {
                    _name = value;
                    _cachedFullName = null;
                    OnRenamed();
                }
            }
        }

        /// <summary>
        /// Called when the type is renamed (Name or Namespace changed).
        /// Subclasses can override to update lookup maps, etc.
        /// </summary>
        protected virtual void OnRenamed() { }

        /// <summary>
        /// The full name of the type (namespace + name). Cached for performance.
        /// </summary>
        public virtual string FullName
        {
            get
            {
                if (_cachedFullName != null)
                    return _cachedFullName;

                if (DeclaringType == null)
                {
                    _cachedFullName = string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
                    return _cachedFullName;
                }

                var nested = Name;
                var current = DeclaringType;
                while (current?.DeclaringType != null)
                {
                    nested = current.Name + "/" + nested;
                    current = current.DeclaringType;
                }

                if (current == null)
                {
                    _cachedFullName = nested;
                    return _cachedFullName;
                }

                var root = string.IsNullOrEmpty(current.Namespace)
                    ? current.Name
                    : $"{current.Namespace}.{current.Name}";
                _cachedFullName = $"{root}/{nested}";
                return _cachedFullName;
            }
        }

        /// <summary>
        /// Invalidates the cached FullName. Call after changing Name, Namespace, or DeclaringType.
        /// </summary>
        public void InvalidateFullNameCache()
        {
            _cachedFullName = null;
        }

        /// <summary>
        /// Gets the original full name of the type, before any renaming occurred.
        /// This is captured on first access and used to match type references after their declaring type is renamed.
        /// </summary>
        public string GetOriginalFullName()
        {
            if (_originalFullNameCaptured)
                return _originalFullName;

            _originalFullName = FullName;
            _originalFullNameCaptured = true;
            return _originalFullName;
        }

        /// <summary>
        /// The module this type reference is scoped to.
        /// </summary>
        public MutableModuleDefinition Module { get; set; }

        /// <summary>
        /// The scope (assembly or module) where this type is defined.
        /// </summary>
        public object Scope { get; set; }

        /// <summary>
        /// For nested types, the declaring type.
        /// </summary>
        public MutableTypeReference DeclaringType
        {
            get => _declaringType;
            set
            {
                _declaringType = value;
                // The full name can be read while the reader has not linked a nested type yet.
                _cachedFullName = null;
            }
        }

        private MutableTypeReference _declaringType;

        /// <summary>
        /// Whether this is a value type.
        /// </summary>
        public bool IsValueType { get; set; }

        /// <summary>
        /// Whether this is a primitive type.
        /// </summary>
        public bool IsPrimitive { get; set; }

        /// <summary>
        /// Whether this is a generic instance.
        /// </summary>
        public virtual bool IsGenericInstance => false;

        /// <summary>
        /// Whether this is an array type.
        /// </summary>
        public virtual bool IsArray => false;

        /// <summary>
        /// Whether this is a by-reference type.
        /// </summary>
        public virtual bool IsByReference => false;

        /// <summary>
        /// Whether this is a pointer type.
        /// </summary>
        public virtual bool IsPointer => false;

        /// <summary>
        /// Resolves this type reference to a type definition.
        /// </summary>
        public virtual MutableTypeDefinition Resolve()
        {
            return this as MutableTypeDefinition;
        }

        public virtual string BaseTypeFullName => string.Empty;

        public virtual IEnumerable<string> InterfaceTypeFullNames => Array.Empty<string>();

        public virtual bool IsPublic => false;

        public virtual bool IsSerializable => false;

        public virtual bool IsSealed => false;

        public virtual bool IsAbstract => false;

        public virtual bool IsEnum { get; set; }

        public virtual IEnumerable<string> CustomAttributeTypeFullNames => Array.Empty<string>();

        IEnumerable<IField> IType.Fields => Array.Empty<IField>();

        string IType.Scope
        {
            get
            {
                if (Scope is MutableAssemblyNameReference asmRef)
                    return asmRef.Name;

                if (Scope is MutableAssemblyNameDefinition asmDef)
                    return asmDef.Name;

                if (Scope is MutableModuleDefinition module)
                    return module.Assembly?.Name?.Name ?? module.Name;

                if (Module?.Assembly?.Name?.Name != null)
                    return Module.Assembly.Name.Name;

                return Scope?.ToString() ?? string.Empty;
            }
        }

        /// <inheritdoc/>
        public override string ToString() => FullName;
    }

    /// <summary>
    /// Represents a generic instance of a type.
    /// </summary>
    public class MutableGenericInstanceType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new generic instance type.
        /// </summary>
        public MutableGenericInstanceType(MutableTypeReference elementType)
            : base(elementType.Namespace, elementType.Name, elementType.Module)
        {
            ElementType = elementType;
            GenericArguments = new System.Collections.Generic.List<MutableTypeReference>();
            IsValueType = elementType.IsValueType;
        }

        /// <summary>
        /// Creates a new generic instance type with preallocated argument capacity.
        /// </summary>
        public MutableGenericInstanceType(MutableTypeReference elementType, int argumentCapacity)
            : base(elementType.Namespace, elementType.Name, elementType.Module)
        {
            ElementType = elementType;
            GenericArguments = new System.Collections.Generic.List<MutableTypeReference>(argumentCapacity > 0 ? argumentCapacity : 0);
            IsValueType = elementType.IsValueType;
        }

        /// <summary>
        /// The element type (the generic type definition).
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <summary>
        /// The generic type arguments.
        /// </summary>
        public System.Collections.Generic.List<MutableTypeReference> GenericArguments { get; }

        /// <inheritdoc/>
        public override bool IsGenericInstance => true;

        /// <inheritdoc/>
        public override string FullName
        {
            get
            {
                if (_cachedFullName != null)
                    return _cachedFullName;

                var args = string.Join(",", GenericArguments.ConvertAll(a => a?.FullName ?? "?"));
                _cachedFullName = $"{ElementType?.FullName ?? "?"}<{args}>";
                return _cachedFullName;
            }
        }
    }

    /// <summary>
    /// Represents an array type.
    /// </summary>
    public class MutableArrayType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new array type.
        /// </summary>
        public MutableArrayType(MutableTypeReference elementType)
            : base(elementType.Namespace, elementType.Name + "[]", elementType.Module)
        {
            ElementType = elementType;
            Rank = 1;
        }

        /// <summary>
        /// Creates a new multi-dimensional array type.
        /// </summary>
        public MutableArrayType(MutableTypeReference elementType, int rank)
            : base(elementType.Namespace, elementType.Name + "[" + new string(',', rank - 1) + "]", elementType.Module)
        {
            ElementType = elementType;
            Rank = rank;
        }

        /// <summary>
        /// The element type.
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <summary>
        /// The number of dimensions.
        /// </summary>
        public int Rank { get; }

        /// <summary>
        /// Whether this was declared with a general array shape (ELEMENT_TYPE_ARRAY), which for
        /// rank 1 is a different type from the vector <c>T[]</c>.
        /// </summary>
        public bool HasShape { get; set; }

        /// <summary>
        /// Declared dimension sizes of a general array shape.
        /// </summary>
        public System.Collections.Generic.IReadOnlyList<int> Sizes { get; set; } = Array.Empty<int>();

        /// <summary>
        /// Declared lower bounds of a general array shape.
        /// </summary>
        public System.Collections.Generic.IReadOnlyList<int> LowerBounds { get; set; } = Array.Empty<int>();

        /// <inheritdoc/>
        public override bool IsArray => true;
    }

    /// <summary>
    /// Represents a by-reference type (ref T).
    /// </summary>
    public class MutableByReferenceType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new by-reference type.
        /// </summary>
        public MutableByReferenceType(MutableTypeReference elementType)
            : base(elementType.Namespace, elementType.Name + "&", elementType.Module)
        {
            ElementType = elementType;
        }

        /// <summary>
        /// The element type.
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <inheritdoc/>
        public override bool IsByReference => true;
    }

    /// <summary>
    /// Represents a pointer type (T*).
    /// </summary>
    public class MutablePointerType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new pointer type.
        /// </summary>
        public MutablePointerType(MutableTypeReference elementType)
            : base(elementType.Namespace, elementType.Name + "*", elementType.Module)
        {
            ElementType = elementType;
        }

        /// <summary>
        /// The element type.
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <inheritdoc/>
        public override bool IsPointer => true;
    }

    /// <summary>
    /// A method signature that is not attached to a method: the operand of <c>calli</c>,
    /// or the shape of a function pointer type.
    /// </summary>
    public class MutableCallSite
    {
        /// <summary>
        /// Creates a new call site signature.
        /// </summary>
        public MutableCallSite(MutableTypeReference returnType)
        {
            ReturnType = returnType;
        }

        /// <summary>The managed or unmanaged calling convention.</summary>
        public System.Reflection.Metadata.SignatureCallingConvention CallingConvention { get; set; }

        /// <summary>Whether an instance pointer is passed.</summary>
        public bool HasThis { get; set; }

        /// <summary>Whether the instance pointer is listed among the parameters.</summary>
        public bool ExplicitThis { get; set; }

        /// <summary>The return type, including any custom modifiers.</summary>
        public MutableTypeReference ReturnType { get; set; }

        /// <summary>The parameter types.</summary>
        public System.Collections.Generic.List<MutableTypeReference> ParameterTypes { get; } = new System.Collections.Generic.List<MutableTypeReference>();

        /// <summary>For vararg signatures, the index of the first variable argument; otherwise -1.</summary>
        public int SentinelIndex { get; set; } = -1;

        /// <inheritdoc/>
        public override string ToString() =>
            $"{CallingConvention} {ReturnType?.FullName} *({string.Join(",", ParameterTypes.ConvertAll(p => p?.FullName ?? "?"))})";
    }

    /// <summary>
    /// Represents a function pointer type (<c>delegate*</c>).
    /// </summary>
    public class MutableFunctionPointerType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new function pointer type.
        /// </summary>
        public MutableFunctionPointerType(MutableCallSite signature, MutableModuleDefinition module)
            : base(string.Empty, "method", module)
        {
            Signature = signature;
        }

        /// <summary>
        /// The signature of the pointed-to method.
        /// </summary>
        public MutableCallSite Signature { get; }

        /// <inheritdoc/>
        public override string FullName => "method " + Signature;
    }

    /// <summary>
    /// Represents a pinned local variable type.
    /// </summary>
    public class MutablePinnedType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new pinned type wrapper.
        /// </summary>
        public MutablePinnedType(MutableTypeReference elementType)
            : base(elementType.Namespace, elementType.Name, elementType.Module)
        {
            ElementType = elementType;
            IsValueType = elementType.IsValueType;
        }

        /// <summary>
        /// The underlying unpinned type.
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <inheritdoc/>
        public override string FullName
        {
            get
            {
                if (_cachedFullName != null)
                    return _cachedFullName;

                _cachedFullName = ElementType?.FullName ?? Name;
                return _cachedFullName;
            }
        }
    }

    /// <summary>
    /// Represents a type with a required or optional custom modifier (modreq/modopt).
    /// This is used for init-only setters (modreq(IsExternalInit)) and other modifier scenarios.
    /// </summary>
    public class MutableModifiedType : MutableTypeReference
    {
        /// <summary>
        /// Creates a new modified type.
        /// </summary>
        /// <param name="modifier">The modifier type (e.g., IsExternalInit).</param>
        /// <param name="elementType">The underlying unmodified type.</param>
        /// <param name="isRequired">True for modreq, false for modopt.</param>
        public MutableModifiedType(MutableTypeReference modifier, MutableTypeReference elementType, bool isRequired)
            : base(elementType.Namespace, elementType.Name, elementType.Module)
        {
            Modifier = modifier;
            ElementType = elementType;
            IsRequired = isRequired;
            IsValueType = elementType.IsValueType;
        }

        /// <summary>
        /// The modifier type.
        /// </summary>
        public MutableTypeReference Modifier { get; }

        /// <summary>
        /// The underlying unmodified type.
        /// </summary>
        public MutableTypeReference ElementType { get; }

        /// <summary>
        /// Whether this is a required modifier (modreq) or optional modifier (modopt).
        /// </summary>
        public bool IsRequired { get; }

        /// <inheritdoc/>
        public override string FullName
        {
            get
            {
                if (_cachedFullName != null)
                    return _cachedFullName;

                _cachedFullName = ElementType?.FullName ?? Name;
                return _cachedFullName;
            }
        }
    }
}
