using System;
using System.Collections.Generic;

namespace LeXtudio.Metadata.Mutable
{
    /// <summary>
    /// A source document referenced by sequence points (portable PDB Document table row).
    /// </summary>
    public sealed class MutableDocument
    {
        public MutableDocument(string name)
        {
            Name = name ?? string.Empty;
        }

        /// <summary>Document path as stored in the PDB.</summary>
        public string Name { get; set; }

        /// <summary>GUID identifying the hash algorithm (for example SHA-256), or <see cref="Guid.Empty"/>.</summary>
        public Guid HashAlgorithm { get; set; }

        /// <summary>Hash of the document contents, or an empty array.</summary>
        public byte[] Hash { get; set; } = Array.Empty<byte>();

        /// <summary>GUID identifying the source language, or <see cref="Guid.Empty"/>.</summary>
        public Guid Language { get; set; }
    }

    /// <summary>
    /// Maps an instruction to a source span. The anchor is the instruction object, not an IL
    /// offset, so the sequence point stays correct when IL is edited and offsets change.
    /// </summary>
    public sealed class MutableSequencePoint
    {
        /// <summary>The instruction that starts this sequence point.</summary>
        public MutableInstruction Instruction { get; set; }

        /// <summary>The document, or null when the point is hidden and has no document.</summary>
        public MutableDocument Document { get; set; }

        public bool IsHidden { get; set; }

        public int StartLine { get; set; }

        public int StartColumn { get; set; }

        public int EndLine { get; set; }

        public int EndColumn { get; set; }
    }

    /// <summary>
    /// A local variable name as recorded in a lexical scope. A slot index can be reused by
    /// different names in different scopes, so the name lives on the scope, not on the variable.
    /// </summary>
    public sealed class MutableScopeVariable
    {
        public int Index { get; set; }

        public string Name { get; set; }

        public bool IsDebuggerHidden { get; set; }
    }

    /// <summary>
    /// A lexical scope. Boundaries are instruction anchors; a null end means the end of the body.
    /// </summary>
    public sealed class MutableLocalScope
    {
        public MutableInstruction StartInstruction { get; set; }

        /// <summary>The first instruction after the scope, or null for the end of the method body.</summary>
        public MutableInstruction EndInstruction { get; set; }

        public List<MutableScopeVariable> Variables { get; } = new List<MutableScopeVariable>();
    }
}
