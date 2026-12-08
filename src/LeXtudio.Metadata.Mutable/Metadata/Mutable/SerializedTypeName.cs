using System;
using System.Collections.Generic;
using System.Text;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// The textual type name used inside custom attribute blobs (ECMA-335 II.23.3 and the reflection type
    /// name grammar). Reading and writing live together, so that a name which is read as a type reference
    /// tree is written back by the same rules after types were renamed.
    /// </summary>
    internal sealed class SerializedTypeName
    {
        private const string Special = "\\+,[]*&";

        private readonly string _text;
        private readonly Func<string, string, MutableTypeReference?, MutableTypeReference> _createType;
        private readonly Func<string, object> _createScope;
        private int _position;

        private SerializedTypeName(string text, Func<string, string, MutableTypeReference?, MutableTypeReference> createType,
            Func<string, object> createScope)
        {
            _text = text;
            _createType = createType;
            _createScope = createScope;
        }

        /// <summary>
        /// Parses a type name. <paramref name="createType"/> receives namespace, name and declaring type,
        /// <paramref name="createScope"/> the assembly name of an assembly qualified type.
        /// Returns <c>null</c> if the text is not a well formed type name.
        /// </summary>
        public static MutableTypeReference? Parse(string text,
            Func<string, string, MutableTypeReference?, MutableTypeReference> createType, Func<string, object> createScope)
        {
            if (string.IsNullOrEmpty(text))
                return null;

            var parser = new SerializedTypeName(text, createType, createScope);
            var result = parser.ParseQualified(false);
            return parser._position == text.Length ? result : null;
        }

        /// <summary>
        /// Formats a type reference tree. <paramref name="assemblyName"/> returns the assembly name to append
        /// to a type, or nothing for a type of the module being written.
        /// </summary>
        public static string Format(MutableTypeReference type, Func<MutableTypeReference, string?> assemblyName)
        {
            var builder = new StringBuilder();
            AppendType(builder, type, assemblyName);
            var assembly = assemblyName(type);
            if (!string.IsNullOrEmpty(assembly))
                builder.Append(", ").Append(assembly);
            return builder.ToString();
        }

        private static void AppendType(StringBuilder builder, MutableTypeReference type, Func<MutableTypeReference, string?> assemblyName)
        {
            switch (type)
            {
                case MutableArrayType array:
                    AppendType(builder, array.ElementType, assemblyName);
                    builder.Append('[');
                    if (array.Rank > 1)
                        builder.Append(',', array.Rank - 1);
                    else if (array.HasShape)
                        builder.Append('*');
                    builder.Append(']');
                    break;
                case MutablePointerType pointer:
                    AppendType(builder, pointer.ElementType, assemblyName);
                    builder.Append('*');
                    break;
                case MutableByReferenceType byReference:
                    AppendType(builder, byReference.ElementType, assemblyName);
                    builder.Append('&');
                    break;
                case MutableGenericInstanceType instance:
                    AppendType(builder, instance.ElementType, assemblyName);
                    builder.Append('[');
                    for (var i = 0; i < instance.GenericArguments.Count; i++)
                    {
                        if (i > 0)
                            builder.Append(',');
                        var argument = instance.GenericArguments[i];
                        var assembly = assemblyName(argument);
                        if (string.IsNullOrEmpty(assembly))
                        {
                            AppendType(builder, argument, assemblyName);
                        }
                        else
                        {
                            builder.Append('[');
                            AppendType(builder, argument, assemblyName);
                            builder.Append(", ").Append(assembly).Append(']');
                        }
                    }

                    builder.Append(']');
                    break;
                default:
                    if (type.DeclaringType != null)
                    {
                        AppendType(builder, type.DeclaringType, assemblyName);
                        builder.Append('+');
                    }
                    else if (!string.IsNullOrEmpty(type.Namespace))
                    {
                        AppendEscaped(builder, type.Namespace);
                        builder.Append('.');
                    }

                    AppendEscaped(builder, type.Name);
                    break;
            }
        }

        private static void AppendEscaped(StringBuilder builder, string name)
        {
            foreach (var character in name)
            {
                if (Special.IndexOf(character) >= 0)
                    builder.Append('\\');
                builder.Append(character);
            }
        }

        private bool At(char character, int offset = 0) =>
            _position + offset < _text.Length && _text[_position + offset] == character;

        // A type with its optional assembly name. Inside generic argument brackets the assembly name
        // ends at the closing bracket, at the top level it is the rest of the text.
        private MutableTypeReference? ParseQualified(bool bracketed)
        {
            var type = ParseType(out var root);
            if (type != null && At(','))
            {
                _position++;
                var end = bracketed ? _text.IndexOf(']', _position) : _text.Length;
                if (end < 0)
                    return null;
                root!.Scope = _createScope(_text.Substring(_position, end - _position).Trim());
                _position = end;
            }

            return type;
        }

        private MutableTypeReference? ParseType(out MutableTypeReference? root)
        {
            root = null;
            MutableTypeReference? type = null;
            while (true)
            {
                var name = ParseName();
                if (name.Length == 0)
                    return null;

                var ns = string.Empty;
                if (type == null)
                {
                    var dot = name.LastIndexOf('.');
                    if (dot > 0)
                    {
                        ns = name.Substring(0, dot);
                        name = name.Substring(dot + 1);
                    }
                }

                type = _createType(ns, name, type);
                root ??= type;
                if (!At('+'))
                    break;
                _position++;
            }

            if (At('[') && !At(']', 1) && !At(',', 1) && !At('*', 1))
            {
                var instance = new MutableGenericInstanceType(type);
                do
                {
                    _position++; // '[' or ','
                    MutableTypeReference? argument;
                    if (At('['))
                    {
                        _position++;
                        argument = ParseQualified(true);
                        if (!At(']'))
                            return null;
                        _position++;
                    }
                    else
                    {
                        argument = ParseType(out _);
                    }

                    if (argument == null)
                        return null;
                    instance.GenericArguments.Add(argument);
                }
                while (At(','));

                if (!At(']'))
                    return null;
                _position++;
                type = instance;
            }

            while (true)
            {
                if (At('*'))
                {
                    type = new MutablePointerType(type);
                    _position++;
                }
                else if (At('&'))
                {
                    type = new MutableByReferenceType(type);
                    _position++;
                }
                else if (At('['))
                {
                    _position++;
                    var rank = 1;
                    var shaped = At('*');
                    if (shaped)
                        _position++;
                    while (At(','))
                    {
                        rank++;
                        _position++;
                    }

                    if (!At(']'))
                        return null;
                    _position++;
                    var array = rank == 1 ? new MutableArrayType(type) : new MutableArrayType(type, rank);
                    array.HasShape = shaped || rank > 1;
                    type = array;
                }
                else
                {
                    return type;
                }
            }
        }

        private string ParseName()
        {
            var builder = new StringBuilder();
            while (_position < _text.Length)
            {
                var character = _text[_position];
                if (character == '\\' && _position + 1 < _text.Length)
                {
                    builder.Append(_text[_position + 1]);
                    _position += 2;
                    continue;
                }

                // '/' is accepted as a nesting separator, as the previous reader did.
                if (character == '/')
                    break;
                if (Special.IndexOf(character) >= 0)
                    break;
                builder.Append(character);
                _position++;
            }

            return builder.ToString();
        }
    }
}
