using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using LeXtudio.Metadata.Abstractions;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Represents a custom attribute in the mutable object model.
    /// This replaces legacy Mono.Cecil.CustomAttribute.
    /// </summary>
    public class MutableCustomAttribute : ICustomAttribute
    {
        /// <summary>
        /// Creates a new custom attribute.
        /// </summary>
        public MutableCustomAttribute(MutableMethodReference constructor)
        {
            Constructor = constructor;
            ConstructorArguments = new List<MutableCustomAttributeArgument>();
            Fields = new List<MutableCustomAttributeNamedArgument>();
            Properties = new List<MutableCustomAttributeNamedArgument>();
        }

        /// <summary>
        /// The constructor method of the attribute.
        /// </summary>
        public MutableMethodReference Constructor { get; set; }

        /// <summary>
        /// The attribute type.
        /// </summary>
        public MutableTypeReference AttributeType => Constructor?.DeclaringType;

        /// <summary>
        /// Positional constructor arguments.
        /// </summary>
        public List<MutableCustomAttributeArgument> ConstructorArguments { get; }

        /// <summary>
        /// Named field arguments.
        /// </summary>
        public List<MutableCustomAttributeNamedArgument> Fields { get; }

        /// <summary>
        /// Named property arguments.
        /// </summary>
        public List<MutableCustomAttributeNamedArgument> Properties { get; }

        public string AttributeTypeName => AttributeType?.FullName ?? string.Empty;

        IMethodDefinition ICustomAttribute.Constructor => Constructor?.Resolve();

        IEnumerable<ICustomAttributeArgument> ICustomAttribute.ConstructorArguments => ConstructorArguments;

        IEnumerable<ICustomAttributeNamedArgument> ICustomAttribute.NamedArguments =>
            Fields.Concat(Properties);

        private byte[] _originalValue;
        private string _originalDescription;

        /// <summary>
        /// Set when the value that was read could not be decoded into this model.
        /// </summary>
        internal bool IsUndecoded { get; set; }

        /// <summary>
        /// Remembers the encoded value this attribute was read from. Call once the model is complete.
        /// </summary>
        internal void CaptureOriginalValue(byte[] value)
        {
            _originalValue = value;
            _originalDescription = Describe();
        }

        /// <summary>
        /// Gets the encoded value that was read, if nothing it encodes has changed since. Writing it
        /// back keeps details the model does not carry, and attributes that could not be decoded.
        /// </summary>
        internal bool TryGetOriginalValue(out byte[] value)
        {
            value = _originalValue;
            if (_originalValue == null)
                return false;

            // Encoding the empty model of a value that could not be decoded would damage it.
            if (IsUndecoded && ConstructorArguments.Count == 0 && Fields.Count == 0 && Properties.Count == 0)
                return true;

            return string.Equals(_originalDescription, Describe(), StringComparison.Ordinal);
        }

        private string Describe()
        {
            var builder = new StringBuilder();
            if (Constructor != null)
            {
                foreach (var parameter in Constructor.Parameters)
                {
                    Describe(builder, parameter.ParameterType);
                    builder.Append(';');
                }
            }

            builder.Append('(');
            foreach (var argument in ConstructorArguments)
            {
                Describe(builder, argument);
            }

            foreach (var named in Fields.Concat(Properties))
            {
                builder.Append(named.IsField ? 'f' : 'p').Append(named.Name).Append('=');
                Describe(builder, named.Argument);
            }

            return builder.ToString();
        }

        private static void Describe(StringBuilder builder, MutableCustomAttributeArgument argument)
        {
            if (argument == null)
            {
                builder.Append("none;");
                return;
            }

            Describe(builder, argument.Type);
            builder.Append(':');
            Describe(builder, argument.Value);
            builder.Append(';');
        }

        private static void Describe(StringBuilder builder, object value)
        {
            switch (value)
            {
                case null:
                    builder.Append("null");
                    break;
                case MutableTypeReference type:
                    Describe(builder, type);
                    break;
                case MutableCustomAttributeArgument argument:
                    Describe(builder, argument);
                    break;
                case string text:
                    builder.Append(text.Length).Append('"').Append(text);
                    break;
                case IEnumerable<MutableCustomAttributeArgument> items:
                    builder.Append('[');
                    foreach (var item in items)
                    {
                        Describe(builder, item);
                    }

                    builder.Append(']');
                    break;
                default:
                    builder.Append(value.GetType().Name).Append(' ')
                        .Append(value is float || value is double
                            ? ((IFormattable)value).ToString("R", CultureInfo.InvariantCulture)
                            : Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }

        // Walks the names itself: FullName is cached and would miss a renamed declaring type.
        private static void Describe(StringBuilder builder, MutableTypeReference type)
        {
            switch (type)
            {
                case null:
                    builder.Append('?');
                    return;
                case MutableArrayType array:
                    Describe(builder, array.ElementType);
                    builder.Append('[').Append(array.Rank).Append(']');
                    return;
                case MutableGenericInstanceType instance:
                    Describe(builder, instance.ElementType);
                    builder.Append('<');
                    foreach (var argument in instance.GenericArguments)
                    {
                        Describe(builder, argument);
                        builder.Append(',');
                    }

                    builder.Append('>');
                    return;
                case MutableByReferenceType byReference:
                    Describe(builder, byReference.ElementType);
                    builder.Append('&');
                    return;
                case MutablePointerType pointer:
                    Describe(builder, pointer.ElementType);
                    builder.Append('*');
                    return;
                case MutableModifiedType modified:
                    Describe(builder, modified.ElementType);
                    Describe(builder, modified.Modifier);
                    return;
                case MutableGenericParameter parameter:
                    builder.Append('!').Append(parameter.Position);
                    return;
            }

            if (type.DeclaringType != null)
            {
                Describe(builder, type.DeclaringType);
                builder.Append('+');
            }
            else if (type.Scope is MutableAssemblyNameReference assembly)
            {
                builder.Append('[').Append(assembly.Name).Append(']');
            }

            builder.Append(type.Namespace).Append('.').Append(type.Name);
        }
    }

    /// <summary>
    /// Represents a custom attribute constructor argument.
    /// </summary>
    public class MutableCustomAttributeArgument : ICustomAttributeArgument
    {
        /// <summary>
        /// Creates a new custom attribute argument.
        /// </summary>
        public MutableCustomAttributeArgument(MutableTypeReference type, object value)
        {
            Type = type;
            Value = value;
        }

        /// <summary>
        /// The type of the argument.
        /// </summary>
        public MutableTypeReference Type { get; set; }

        /// <summary>
        /// The value of the argument.
        /// </summary>
        public object Value { get; set; }

        /// <summary>
        /// Whether the field or property is declared as <see cref="object"/>, so that the value
        /// has to be written together with its type.
        /// </summary>
        public bool IsBoxed { get; set; }

        public string TypeName => Type?.FullName ?? string.Empty;
    }

    /// <summary>
    /// Represents a named custom attribute argument.
    /// </summary>
    public class MutableCustomAttributeNamedArgument : ICustomAttributeNamedArgument
    {
        /// <summary>
        /// Creates a new named custom attribute argument.
        /// </summary>
        public MutableCustomAttributeNamedArgument(string name, MutableCustomAttributeArgument argument, bool isField = false)
        {
            Name = name;
            Argument = argument;
            IsField = isField;
        }

        /// <summary>
        /// The name of the field or property.
        /// </summary>
        public string Name { get; set; }

        public bool IsField { get; set; }

        /// <summary>
        /// The argument value.
        /// </summary>
        public MutableCustomAttributeArgument Argument { get; set; }

        ICustomAttributeArgument ICustomAttributeNamedArgument.Argument => Argument;
    }
}
