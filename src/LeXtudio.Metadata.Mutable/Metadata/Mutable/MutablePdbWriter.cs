using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// Builds a portable PDB from the debug anchors held by method bodies.
    /// The layout follows the Portable PDB specification and the way Roslyn emits it:
    /// one MethodDebugInformation row per MethodDef (in RID order), then local scopes.
    /// </summary>
    internal static class MutablePdbWriter
    {
        /// <summary>
        /// Builds the PDB and the debug directory describing it.
        /// Offsets are read from the instructions, so call this after IL has been encoded.
        /// </summary>
        public static DebugDirectoryBuilder Build(
            MetadataBuilder mainMetadata,
            IReadOnlyDictionary<MutableMethodDefinition, MethodDefinitionHandle> methods,
            IReadOnlyDictionary<MutableMethodBody, (StandaloneSignatureHandle LocalSignature, int CodeSize)> bodies,
            MethodDefinitionHandle entryPoint,
            string pdbFileName,
            bool embed,
            bool writeLocalNames,
            out BlobBuilder pdbBlob)
        {
            var pdb = new MetadataBuilder();
            var documents = new Dictionary<MutableDocument, DocumentHandle>();
            int variableRows = 0;

            var byRid = new Dictionary<int, MutableMethodDefinition>();
            int maxRid = 0;
            foreach (var pair in methods)
            {
                int rid = MetadataTokens.GetRowNumber(pair.Value);
                byRid[rid] = pair.Key;
                if (rid > maxRid)
                {
                    maxRid = rid;
                }
            }

            for (int rid = 1; rid <= maxRid; rid++)
            {
                if (!byRid.TryGetValue(rid, out var method) ||
                    method.Body == null ||
                    !bodies.TryGetValue(method.Body, out var encoded))
                {
                    pdb.AddMethodDebugInformation(default, default);
                    continue;
                }

                WriteMethod(pdb, documents, method.Body, encoded.LocalSignature, encoded.CodeSize,
                    MetadataTokens.MethodDefinitionHandle(rid), writeLocalNames, ref variableRows);
            }

            var builder = new PortablePdbBuilder(pdb, mainMetadata.GetRowCounts(), entryPoint, ComputeContentId);
            pdbBlob = new BlobBuilder();
            var contentId = builder.Serialize(pdbBlob);

            var directory = new DebugDirectoryBuilder();
            directory.AddCodeViewEntry(pdbFileName, contentId, builder.FormatVersion);
            if (embed)
            {
                directory.AddEmbeddedPortablePdbEntry(pdbBlob, builder.FormatVersion);
            }
            else
            {
                using var sha = SHA256.Create();
                var checksum = sha.ComputeHash(pdbBlob.ToArray());
                directory.AddPdbChecksumEntry("SHA256", ImmutableArray.Create(checksum));
            }

            return directory;
        }

        private static void WriteMethod(
            MetadataBuilder pdb,
            Dictionary<MutableDocument, DocumentHandle> documents,
            MutableMethodBody body,
            StandaloneSignatureHandle localSignature,
            int codeSize,
            MethodDefinitionHandle method,
            bool writeLocalNames,
            ref int variableRows)
        {
            HashSet<MutableInstruction> live = null;
            if (body.SequencePoints.Count > 0 || body.Scopes.Count > 0)
            {
                live = new HashSet<MutableInstruction>(body.Instructions);
            }

            var points = CollectSequencePoints(body, live);
            if (points.Count == 0)
            {
                pdb.AddMethodDebugInformation(default, default);
            }
            else
            {
                var blob = SerializeSequencePoints(pdb, documents, localSignature, points, out var singleDocument);
                pdb.AddMethodDebugInformation(singleDocument, blob);
            }

            if (points.Count == 0 && body.Scopes.Count == 0)
            {
                return;
            }

            var scopes = new List<(int Start, int End, MutableLocalScope Scope)>();
            foreach (var scope in body.Scopes)
            {
                if (scope.StartInstruction == null || !live.Contains(scope.StartInstruction))
                {
                    continue;
                }

                int start = scope.StartInstruction.Offset;
                int end = scope.EndInstruction != null && live.Contains(scope.EndInstruction)
                    ? scope.EndInstruction.Offset
                    : codeSize;
                if (end < start)
                {
                    continue;
                }

                scopes.Add((start, end, scope));
            }

            if (scopes.Count == 0)
            {
                // Like Roslyn, always describe the whole method with a root scope.
                pdb.AddLocalScope(method, default, MetadataTokens.LocalVariableHandle(variableRows + 1),
                    MetadataTokens.LocalConstantHandle(1), 0, codeSize);
                return;
            }

            // Scopes must be ordered by start offset ascending, then by end offset descending.
            foreach (var item in scopes.OrderBy(s => s.Start).ThenByDescending(s => s.End))
            {
                pdb.AddLocalScope(method, default, MetadataTokens.LocalVariableHandle(variableRows + 1),
                    MetadataTokens.LocalConstantHandle(1), item.Start, item.End - item.Start);

                if (!writeLocalNames)
                {
                    continue;
                }

                foreach (var variable in item.Scope.Variables)
                {
                    pdb.AddLocalVariable(
                        variable.IsDebuggerHidden ? LocalVariableAttributes.DebuggerHidden : LocalVariableAttributes.None,
                        variable.Index,
                        pdb.GetOrAddString(variable.Name ?? string.Empty));
                    variableRows++;
                }
            }
        }

        private sealed class Point
        {
            public int Offset;
            public MutableSequencePoint Source;
            public MutableDocument Document;
        }

        /// <summary>
        /// Resolves anchors to current offsets, drops anchors whose instruction left the body,
        /// orders by offset and keeps one point per offset. Hidden points inherit the document
        /// of a neighbour because the blob format only stores documents for visible points.
        /// </summary>
        private static List<Point> CollectSequencePoints(MutableMethodBody body, HashSet<MutableInstruction> live)
        {
            var result = new List<Point>();
            if (live == null)
            {
                return result;
            }

            foreach (var sp in body.SequencePoints)
            {
                if (sp.Instruction != null && live.Contains(sp.Instruction))
                {
                    result.Add(new Point { Offset = sp.Instruction.Offset, Source = sp, Document = sp.Document });
                }
            }

            // Stable sort, then keep the last point written for a given offset.
            result = result.OrderBy(p => p.Offset).ToList();
            for (int i = result.Count - 2; i >= 0; i--)
            {
                if (result[i].Offset == result[i + 1].Offset)
                {
                    result.RemoveAt(i);
                }
            }

            MutableDocument current = result.Select(p => p.Document).FirstOrDefault(d => d != null);
            if (current == null)
            {
                result.Clear();
                return result;
            }

            foreach (var p in result)
            {
                if (p.Document == null)
                {
                    p.Document = current;
                }
                else
                {
                    current = p.Document;
                }
            }

            return result;
        }

        private static BlobHandle SerializeSequencePoints(
            MetadataBuilder pdb,
            Dictionary<MutableDocument, DocumentHandle> documents,
            StandaloneSignatureHandle localSignature,
            List<Point> points,
            out DocumentHandle singleDocument)
        {
            var writer = new BlobBuilder();
            writer.WriteCompressedInteger(MetadataTokens.GetRowNumber(localSignature));

            var first = points[0].Document;
            var previousDocument = points.All(p => ReferenceEquals(p.Document, first)) ? first : null;
            singleDocument = previousDocument != null ? GetOrAddDocument(pdb, documents, previousDocument) : default;

            int previousNonHiddenLine = -1;
            int previousNonHiddenColumn = -1;

            for (int i = 0; i < points.Count; i++)
            {
                var current = points[i];
                if (!ReferenceEquals(previousDocument, current.Document))
                {
                    var handle = GetOrAddDocument(pdb, documents, current.Document);
                    if (previousDocument != null)
                    {
                        // document-record marker
                        writer.WriteCompressedInteger(0);
                    }

                    writer.WriteCompressedInteger(MetadataTokens.GetRowNumber(handle));
                    previousDocument = current.Document;
                }

                writer.WriteCompressedInteger(i == 0 ? current.Offset : current.Offset - points[i - 1].Offset);

                var sp = current.Source;
                if (sp.IsHidden)
                {
                    writer.WriteInt16(0);
                    continue;
                }

                int deltaLines = sp.EndLine - sp.StartLine;
                int deltaColumns = sp.EndColumn - sp.StartColumn;
                if (deltaLines == 0 && deltaColumns == 0)
                {
                    // Only hidden points may be empty; widen by one column.
                    deltaColumns = 1;
                }

                writer.WriteCompressedInteger(deltaLines);
                if (deltaLines == 0)
                {
                    writer.WriteCompressedInteger(deltaColumns);
                }
                else
                {
                    writer.WriteCompressedSignedInteger(deltaColumns);
                }

                if (previousNonHiddenLine < 0)
                {
                    writer.WriteCompressedInteger(sp.StartLine);
                    writer.WriteCompressedInteger(sp.StartColumn);
                }
                else
                {
                    writer.WriteCompressedSignedInteger(sp.StartLine - previousNonHiddenLine);
                    writer.WriteCompressedSignedInteger(sp.StartColumn - previousNonHiddenColumn);
                }

                previousNonHiddenLine = sp.StartLine;
                previousNonHiddenColumn = sp.StartColumn;
            }

            return pdb.GetOrAddBlob(writer);
        }

        private static DocumentHandle GetOrAddDocument(
            MetadataBuilder pdb,
            Dictionary<MutableDocument, DocumentHandle> documents,
            MutableDocument document)
        {
            if (documents.TryGetValue(document, out var existing))
            {
                return existing;
            }

            var handle = pdb.AddDocument(
                pdb.GetOrAddDocumentName(document.Name),
                document.HashAlgorithm == Guid.Empty ? default : pdb.GetOrAddGuid(document.HashAlgorithm),
                document.Hash == null || document.Hash.Length == 0 ? default : pdb.GetOrAddBlob(document.Hash),
                document.Language == Guid.Empty ? default : pdb.GetOrAddGuid(document.Language));
            documents[document] = handle;
            return handle;
        }

        /// <summary>Content-based id so identical inputs produce identical PDBs.</summary>
        private static BlobContentId ComputeContentId(IEnumerable<Blob> blobs)
        {
            using var sha = SHA256.Create();
            foreach (var blob in blobs)
            {
                var segment = blob.GetBytes();
                sha.TransformBlock(segment.Array, segment.Offset, segment.Count, null, 0);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BlobContentId.FromHash(sha.Hash);
        }
    }
}
