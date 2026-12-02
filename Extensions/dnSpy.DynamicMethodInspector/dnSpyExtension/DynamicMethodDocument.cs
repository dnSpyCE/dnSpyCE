using System;
using System.Globalization;
using System.IO;
using System.Threading;

using dnlib.DotNet;
using dnlib.PE;

using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Documents;

namespace DynamicMethodInspector.DnSpyExtension
{
    /// <summary>
    /// The dnSpy document that holds a rebuilt DynamicMethod, backed purely by a byte[] we read
    /// out of the debuggee's heap. Nothing is ever written to disk on either side.
    ///
    /// WHY A CUSTOM DOCUMENT TYPE (and not DsDocumentInfo.CreateInMemory):
    ///
    /// CreateInMemory works and is one line, but it routes through DefaultDsDocumentProvider,
    /// which keys the document with <c>new FilenameKey(info.Name)</c>. FilenameKey's public
    /// constructor runs the name through Path.GetFullPath, while the document that actually gets
    /// stored (DsDotNetDocument) keys itself with the internal FilenameKey.CreateFullPath, which
    /// does not. For any name that isn't already a rooted, canonical path the two keys disagree
    /// and TryGetOrCreate's cache lookup misses, so every dump re-parses the PE image before
    /// GetOrAdd notices the duplicate and throws the new one away. It also leaves an (empty, but
    /// present) &lt;Document/&gt; element in the settings file, because DocumentList.Update happily
    /// records any non-auto-loaded document and DsDocumentInfoSerializer.Save then bails out on
    /// the non-serialisable Data callback.
    ///
    /// Owning the document type removes the whole class of problem: the key is an opaque string we
    /// mint ourselves (so it is exactly as unique as we want it to be, with no filesystem
    /// semantics anywhere near it), and SerializedDocument returns null so no persistence layer
    /// ever tries to write or restore it. This mirrors dnSpy's own
    /// Extensions/dnSpy.Debugger/dnSpy.Debugger.DotNet/Metadata/MemoryModuleDefDocument.cs, which
    /// is the same shape for the same reasons.
    ///
    /// The virtual filename is still path-shaped (%TEMP%\DynamicMethodInspector\&lt;name&gt;.dll)
    /// even though no such file exists, because it becomes ModuleDef.Location and dnSpy shows it
    /// in tooltips and the assembly node; a path-shaped string is what users expect to see there.
    ///
    /// ==================== v2.4 FIXES ====================
    ///
    /// (I) <see cref="IsActive"/> IS NOW OVERRIDDEN. DsDotNetDocumentBase implements
    ///     IInMemoryDocument and its IsActive defaults to <c>true</c> forever. dnSpy's
    ///     File ▸ "Close Old In-Memory Modules" command collects exactly the top-level assembly
    ///     nodes whose <c>(doc as IInMemoryDocument)?.IsActive == false</c>
    ///     (dnSpy 6.6.0: AsmEditor/Commands/CloseOldInMemoryModulesCommand.cs:51), and both of
    ///     dnSpy's own heap-backed documents participate — MemoryModuleDefDocument with
    ///     <c>Process.State != Terminated</c> and DynamicModuleDefDocument with
    ///     <c>!DbgModule.IsClosed</c>. Ours never went stale, so every DynamicMethod ever dumped
    ///     stayed in the tree for the rest of the dnSpy session and the one bulk-cleanup affordance
    ///     dnSpy offers was a no-op for it. This document is a snapshot of a process's heap; when
    ///     that process is gone, so is its reason to exist.
    ///
    /// (1) <see cref="IDisposable"/> is implemented, matching DsDotNetDocument. dnSpy only calls it
    ///     on the "a newly created document lost a race and is being thrown away" path
    ///     (DsDocumentService.cs:335,405,411) — which is precisely the path
    ///     OpenDynamicMethodCommand.OpenAssembly hits when Find() returns an existing document — so
    ///     this is about not leaking a parsed ModuleDefMD on that branch, nothing more.
    /// </summary>
    sealed class DynamicMethodDocument : DsDotNetDocumentBase, IDisposable
    {
        readonly DynamicMethodDocKey key;
        readonly bool isAssemblyNode;

        /// <summary>
        /// The process this snapshot came out of, or null when it isn't known (the file-transport
        /// fallback). Only used for <see cref="IsActive"/>.
        /// </summary>
        readonly DbgProcess? process;

        /// <summary>
        /// The raw PE bytes. Strictly redundant — dnlib's PEImage already holds the array through
        /// its data reader factory — but holding it explicitly makes the lifetime obvious and lets
        /// the child module documents share the same buffer rather than looking reachable only via
        /// the module graph.
        /// </summary>
        readonly byte[] data;

        public override IDsDocumentNameKey Key => key;

        /// <summary>
        /// null: this document exists only for as long as dnSpy is running. Returning a
        /// DsDocumentInfo here would put it in the persisted document list and in the "reload all
        /// assemblies" set, neither of which can do anything useful with a heap snapshot from a
        /// process that has since exited.
        /// </summary>
        public override DsDocumentInfo? SerializedDocument => null;

        /// <summary>
        /// false once the process this snapshot came from has terminated. See the class remarks:
        /// this is what lets dnSpy's File ▸ "Close Old In-Memory Modules" clean these up, exactly
        /// as it cleans up dnSpy's own memory- and dynamic-module documents.
        ///
        /// When we don't know the process (file-transport fallback) we stay active, because
        /// "unknown" must not be reported as "dead".
        /// </summary>
        public override bool IsActive =>
            process is null || process.State != DbgProcessState.Terminated;

        DynamicMethodDocument(ModuleDef module, DynamicMethodDocKey key, byte[] data,
                              bool isAssemblyNode, DbgProcess? process)
            : base(module, loadSyms: false)
        {
            this.key = key ?? throw new ArgumentNullException(nameof(key));
            this.data = data ?? throw new ArgumentNullException(nameof(data));
            this.isAssemblyNode = isAssemblyNode;
            this.process = process;
        }

        /// <summary>
        /// Parse <paramref name="peBytes"/> into a document. Returns null if the bytes aren't a
        /// loadable .NET PE image (which would mean the rebuilder produced something invalid).
        ///
        /// The module context comes from DsDotNetDocumentBase.CreateModuleContext(assemblyResolver)
        /// — dnSpy's own resolver — so references out of the rebuilt module resolve against the
        /// assemblies already open in dnSpy instead of against whatever happens to be on disk.
        /// </summary>
        public static DynamicMethodDocument? TryCreate(IDsDocumentService documentService,
                                                       byte[] peBytes, string virtualFilename,
                                                       string keyId, DbgProcess? process)
        {
            if (documentService is null)
                throw new ArgumentNullException(nameof(documentService));
            if (peBytes is null || peBytes.Length == 0)
                return null;

            try
            {
                var peImage = new PEImage(peBytes, virtualFilename, ImageLayout.File, verify: true);

                var options = new ModuleCreationOptions(
                    CreateModuleContext(documentService.AssemblyResolver));
                options.TryToLoadPdbFromDisk = false;

                var module = ModuleDefMD.Load(peImage, options);
                module.Location = virtualFilename;

                return new DynamicMethodDocument(module, new DynamicMethodDocKey(keyId), peBytes,
                                                 isAssemblyNode: true, process: process);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// An assembly node's children are its modules. Same shape as DsDotNetDocument's, except
        /// the child documents are ours too, so they also stay out of every persistence path.
        /// </summary>
        protected override TList<IDsDocument> CreateChildren()
        {
            var list = new TList<IDsDocument>();
            var asm = AssemblyDef;
            if (!isAssemblyNode || asm is null)
                return list;

            int i = 0;
            foreach (var module in asm.Modules)
                list.Add(new DynamicMethodDocument(module, key.CreateChildKey(i++), data,
                                                   isAssemblyNode: false, process: process));
            return list;
        }

        /// <summary>
        /// Same contract as DsDotNetDocument.Dispose. dnSpy calls this only when it discards a
        /// document it has just built because an equivalent one already existed; nothing in dnSpy
        /// disposes documents on Remove() or Clear(), so this is NOT a general cleanup hook.
        /// </summary>
        public void Dispose()
        {
            try { ModuleDef?.Dispose(); }
            catch { /* a snapshot-backed module has no unmanaged state worth failing over */ }
        }

        /// <summary>
        /// A fresh per-dump identity: an opaque key id plus a path-shaped display name.
        ///
        /// Both come from one atomic counter bump, so the key and the name can never drift apart.
        ///
        /// Uniqueness matters on both halves. IDsDocumentService.Find compares keys, so reusing a
        /// key id would make a later dump silently resolve to an earlier dump's document. And the
        /// name ends up as ModuleDef.Location, which is what the user reads in the tree — two
        /// dumps of the same DynamicMethod should be distinguishable there too.
        ///
        /// The session GUID keeps two dnSpy windows debugging the same target from colliding.
        /// </summary>
        internal static (string keyId, string virtualFilename) NewIdentity(string? methodName,
                                                                          string extension)
        {
            int n = Interlocked.Increment(ref counter);
            string seq = n.ToString(CultureInfo.InvariantCulture);
            string safe = SanitizeFileName(methodName);

            string keyId = "DynamicMethodInspector:" + SessionId.ToString("N") + ":" + seq + ":" + safe;

            // Path-shaped, but deliberately never created. See the class remarks.
            string virtualFilename = Path.Combine(Path.GetTempPath(), "DynamicMethodInspector",
                                                  safe + "_" + seq + extension);

            return (keyId, virtualFilename);
        }

        internal static string SanitizeFileName(string? s)
        {
            if (string.IsNullOrEmpty(s))
                return "dynmethod";
            string r = s!;
            foreach (char c in Path.GetInvalidFileNameChars())
                r = r.Replace(c, '_');
            return r.Length > 60 ? r.Substring(0, 60) : r;
        }

        static readonly Guid SessionId = Guid.NewGuid();
        static int counter;

        sealed class DynamicMethodDocKey : IDsDocumentNameKey
        {
            readonly string id;

            public DynamicMethodDocKey(string id) =>
                this.id = id ?? throw new ArgumentNullException(nameof(id));

            public DynamicMethodDocKey CreateChildKey(int index) =>
                new DynamicMethodDocKey(id + ":mod" + index.ToString(CultureInfo.InvariantCulture));

            // IDsDocumentNameKey is a bare marker interface; dnSpy compares keys with Equals(), so
            // the identity lives entirely in these two overrides.
            public override bool Equals(object? obj) =>
                obj is DynamicMethodDocKey o && StringComparer.Ordinal.Equals(id, o.id);

            public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(id);

            public override string ToString() => id;
        }
    }
}
