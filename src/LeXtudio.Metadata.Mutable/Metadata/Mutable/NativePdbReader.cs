using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.InteropServices;
using Microsoft.DiaSymReader;
using Microsoft.Extensions.Logging;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Reads debug information from a native (Windows, MSF) PDB through Microsoft.DiaSymReader and
    /// maps it onto the same sequence point / scope model that portable PDBs use.
    /// Windows only: the reader is a COM component.
    /// </summary>
    internal sealed unsafe class NativePdbReader : IDisposable
    {
        private const int HiddenLine = 0xFEEFEE;
        private const int E_FAIL = unchecked((int)0x80004005);

        private readonly Stream _stream;
        private readonly ISymUnmanagedReader3 _reader;
        private readonly Dictionary<string, MutableDocument> _documents = new Dictionary<string, MutableDocument>(StringComparer.OrdinalIgnoreCase);

        private NativePdbReader(Stream stream, ISymUnmanagedReader3 reader)
        {
            _stream = stream;
            _reader = reader;
        }

        /// <summary>True when the file starts with the MSF signature used by native PDBs.</summary>
        public static bool IsNativePdb(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var header = new byte[19];
                int read = stream.Read(header, 0, header.Length);
                // "Microsoft C/C++ MSF 7.00"
                return read == header.Length &&
                       header[0] == (byte)'M' && header[1] == (byte)'i' && header[2] == (byte)'c' && header[3] == (byte)'r' &&
                       header[16] == (byte)'M' && header[17] == (byte)'S' && header[18] == (byte)'F';
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        public static NativePdbReader TryOpen(string pdbPath, MetadataReader metadata)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                return null;
            }

            FileStream stream = null;
            try
            {
                stream = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var reader = SymUnmanagedReaderFactory.CreateReader<ISymUnmanagedReader3>(
                    stream,
                    new MetadataAdapter(metadata),
                    SymUnmanagedReaderCreationOptions.UseComRegistry);
                return new NativePdbReader(stream, reader);
            }
            catch (Exception ex)
            {
                // DllNotFound, COM registration missing, unsupported platform, corrupt PDB ...
                LoggerService.Logger.LogDebug($"NativePdbReader: could not open '{pdbPath}': {ex.GetType().Name}: {ex.Message}");
                stream?.Dispose();
                return null;
            }
        }

        public void Dispose()
        {
            if (_reader != null && Marshal.IsComObject(_reader))
            {
                Marshal.ReleaseComObject(_reader);
            }

            _stream.Dispose();
        }

        /// <summary>
        /// Fills sequence points and scopes for a method. Offsets are the original IL offsets.
        /// </summary>
        public void ReadMethod(MutableMethodBody body, int methodToken, Dictionary<int, MutableInstruction> byOffset, int ilLength)
        {
            ISymUnmanagedMethod method = null;
            try
            {
                if (_reader.GetMethod(methodToken, out method) < 0 || method == null)
                {
                    // E_FAIL: the PDB has no information for this method.
                    return;
                }

                ReadSequencePoints(method, body, byOffset);

                if (method.GetRootScope(out var root) >= 0 && root != null)
                {
                    try
                    {
                        ReadScope(root, body, byOffset, ilLength);
                    }
                    finally
                    {
                        Release(root);
                    }
                }
            }
            finally
            {
                Release(method);
            }
        }

        private void ReadSequencePoints(ISymUnmanagedMethod method, MutableMethodBody body, Dictionary<int, MutableInstruction> byOffset)
        {
            if (method.GetSequencePointCount(out int count) < 0 || count <= 0)
            {
                return;
            }

            var offsets = new int[count];
            var documents = new ISymUnmanagedDocument[count];
            var lines = new int[count];
            var columns = new int[count];
            var endLines = new int[count];
            var endColumns = new int[count];

            if (method.GetSequencePoints(count, out int actual, offsets, documents, lines, columns, endLines, endColumns) < 0)
            {
                return;
            }

            try
            {
                for (int i = 0; i < actual; i++)
                {
                    if (!byOffset.TryGetValue(offsets[i], out var anchor))
                    {
                        continue;
                    }

                    bool hidden = lines[i] == HiddenLine;
                    body.SequencePoints.Add(new MutableSequencePoint
                    {
                        Instruction = anchor,
                        Document = GetDocument(documents[i]),
                        IsHidden = hidden,
                        StartLine = lines[i],
                        StartColumn = columns[i],
                        EndLine = endLines[i],
                        EndColumn = endColumns[i]
                    });
                }
            }
            finally
            {
                for (int i = 0; i < actual; i++)
                {
                    Release(documents[i]);
                }
            }
        }

        private void ReadScope(ISymUnmanagedScope scope, MutableMethodBody body, Dictionary<int, MutableInstruction> byOffset, int ilLength)
        {
            if (scope.GetStartOffset(out int start) >= 0 && scope.GetEndOffset(out int end) >= 0)
            {
                var variables = ReadVariables(scope);
                if (variables.Count > 0 && byOffset.TryGetValue(start, out var startInstruction))
                {
                    // Native end offsets are exclusive for C#-style scopes.
                    MutableInstruction endInstruction = null;
                    if (end < ilLength)
                    {
                        byOffset.TryGetValue(end, out endInstruction);
                    }

                    var result = new MutableLocalScope
                    {
                        StartInstruction = startInstruction,
                        EndInstruction = endInstruction
                    };
                    result.Variables.AddRange(variables);
                    body.Scopes.Add(result);
                }
            }

            if (scope.GetChildren(0, out int childCount, null) >= 0 && childCount > 0)
            {
                var children = new ISymUnmanagedScope[childCount];
                if (scope.GetChildren(childCount, out int actual, children) >= 0)
                {
                    for (int i = 0; i < actual; i++)
                    {
                        try
                        {
                            ReadScope(children[i], body, byOffset, ilLength);
                        }
                        finally
                        {
                            Release(children[i]);
                        }
                    }
                }
            }
        }

        private static List<MutableScopeVariable> ReadVariables(ISymUnmanagedScope scope)
        {
            var result = new List<MutableScopeVariable>();
            if (scope.GetLocalCount(out int count) < 0 || count <= 0)
            {
                return result;
            }

            var locals = new ISymUnmanagedVariable[count];
            if (scope.GetLocals(count, out int actual, locals) < 0)
            {
                return result;
            }

            for (int i = 0; i < actual; i++)
            {
                var local = locals[i];
                try
                {
                    string name = ReadString(local.GetName);
                    local.GetAddressField1(out int slot);
                    local.GetAttributes(out int attributes);
                    result.Add(new MutableScopeVariable
                    {
                        Index = slot,
                        Name = name,
                        // VAR_IS_COMP_GEN
                        IsDebuggerHidden = (attributes & 1) != 0
                    });
                }
                finally
                {
                    Release(local);
                }
            }

            return result;
        }

        private MutableDocument GetDocument(ISymUnmanagedDocument document)
        {
            if (document == null)
            {
                return null;
            }

            string url = ReadString(document.GetUrl);
            if (_documents.TryGetValue(url, out var existing))
            {
                return existing;
            }

            var result = new MutableDocument(url);
            var algorithm = Guid.Empty;
            if (document.GetChecksumAlgorithmId(ref algorithm) >= 0)
            {
                result.HashAlgorithm = algorithm;
            }

            var language = Guid.Empty;
            if (document.GetLanguage(ref language) >= 0)
            {
                result.Language = language;
            }

            if (document.GetChecksum(0, out int length, null) >= 0 && length > 0)
            {
                var hash = new byte[length];
                if (document.GetChecksum(length, out length, hash) >= 0)
                {
                    result.Hash = hash;
                }
            }

            _documents[url] = result;
            return result;
        }

        private delegate int StringGetter(int bufferLength, out int length, char[] buffer);

        /// <summary>Calls the usual two-step COM string getter (size query, then fill).</summary>
        private static string ReadString(StringGetter getter)
        {
            if (getter(0, out int length, null) < 0 || length <= 0)
            {
                return string.Empty;
            }

            var buffer = new char[length];
            if (getter(length, out length, buffer) < 0)
            {
                return string.Empty;
            }

            // The length includes the terminating NUL.
            return length > 0 && buffer[length - 1] == '\0' ? new string(buffer, 0, length - 1) : new string(buffer, 0, length);
        }

        private static void Release(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                Marshal.ReleaseComObject(comObject);
            }
        }

        /// <summary>
        /// Supplies the metadata the PDB reader needs to resolve tokens, backed by the image being read.
        /// </summary>
        private sealed class MetadataAdapter : ISymReaderMetadataProvider
        {
            private readonly MetadataReader _metadata;

            public MetadataAdapter(MetadataReader metadata)
            {
                _metadata = metadata;
            }

            public bool TryGetStandaloneSignature(int standaloneSignatureToken, out byte* signature, out int length)
            {
                signature = null;
                length = 0;
                try
                {
                    var handle = (StandaloneSignatureHandle)MetadataTokens.Handle(standaloneSignatureToken);
                    var blob = _metadata.GetBlobReader(_metadata.GetStandaloneSignature(handle).Signature);
                    signature = blob.StartPointer;
                    length = blob.Length;
                    return true;
                }
                catch (Exception ex) when (ex is BadImageFormatException || ex is InvalidCastException || ex is ArgumentException)
                {
                    return false;
                }
            }

            public bool TryGetTypeDefinitionInfo(int typeDefinitionToken, out string namespaceName, out string typeName, out TypeAttributes attributes)
            {
                namespaceName = null;
                typeName = null;
                attributes = default;
                try
                {
                    var definition = _metadata.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.Handle(typeDefinitionToken));
                    namespaceName = _metadata.GetString(definition.Namespace);
                    typeName = _metadata.GetString(definition.Name);
                    attributes = definition.Attributes;
                    return true;
                }
                catch (Exception ex) when (ex is BadImageFormatException || ex is InvalidCastException || ex is ArgumentException)
                {
                    return false;
                }
            }

            public bool TryGetTypeReferenceInfo(int typeReferenceToken, out string namespaceName, out string typeName)
            {
                namespaceName = null;
                typeName = null;
                try
                {
                    var reference = _metadata.GetTypeReference((TypeReferenceHandle)MetadataTokens.Handle(typeReferenceToken));
                    namespaceName = _metadata.GetString(reference.Namespace);
                    typeName = _metadata.GetString(reference.Name);
                    return true;
                }
                catch (Exception ex) when (ex is BadImageFormatException || ex is InvalidCastException || ex is ArgumentException)
                {
                    return false;
                }
            }
        }
    }
}
