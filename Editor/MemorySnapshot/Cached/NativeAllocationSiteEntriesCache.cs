using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.MemoryProfiler.Editor.Containers;
using Unity.MemoryProfiler.Editor.Format.QueriedSnapshot;
using UnityEditor;

namespace Unity.MemoryProfiler.Editor
{
    internal partial class CachedSnapshot
    {
        public class NativeAllocationSiteEntriesCache : IDisposable
        {
            // Call Side Ids are pointers, so 0 is an invalid Site Id
            public const ulong SiteIdNullPointer = 0;
            public long Count;
            /// <summary>
            /// The Id of the callstack is essentially the address of the pointer of the recorded callstack.
            /// Before a new callstack is allocated to be tracked as associated with an allocated pointer,
            /// it's hash value and exact memory contents are being checked against previous hash-mapped callstacks.
            /// If the same callstack has already been recorded, it is reused and its refcount is increased.
            ///
            /// If an allocation is deleted and was the last one from this callstack, the tracked callstack is removed
            /// so there _can_ be callstacks that match, while their Id does not, but _not_ within the same snapshot.
            ///
            /// This also holds true for snapshots from versions before 6000.3.0a1 introduced the commandline argument
            /// to enable callstack reporting, though in those cases, hash-clashes were not handled and thus allocations
            /// could have been misattributed to the same callstack if their callstack had the same hash result.
            /// However, in those cases, no other callstack was reported either, so the Id is still enough to identify them.
            /// </summary>
            public DynamicArray<ulong> Id = default;
            public DynamicArray<int> MemoryLabelIndex = default;
            public readonly Dictionary<ulong, long> IdToIndex;

            public NestedDynamicArray<ulong> callstackSymbols => m_callstackSymbolsReadOp.CompleteReadAndGetNestedResults();
            NestedDynamicSizedArrayReadOperation<ulong> m_callstackSymbolsReadOp;

            ulong m_OpenSnapshotId = 0;

            unsafe public NativeAllocationSiteEntriesCache(ref IFileReader reader)
            {
                Count = reader.GetEntryCount(EntryType.NativeAllocationSites_Id);

                if (Count == 0)
                    return;

                Id = reader.Read(EntryType.NativeAllocationSites_Id, 0, Count, Allocator.Persistent).Result.Reinterpret<ulong>();
                MemoryLabelIndex = reader.Read(EntryType.NativeAllocationSites_MemoryLabelIndex, 0, Count, Allocator.Persistent).Result.Reinterpret<int>();

                m_callstackSymbolsReadOp = reader.AsyncReadDynamicSizedArray<ulong>(EntryType.NativeAllocationSites_CallstackSymbols, 0, Count, Allocator.Persistent);
                IdToIndex = new Dictionary<ulong, long>((int)Count);
                for (long idx = 0; idx < Count; idx++)
                {
                    IdToIndex[Id[idx]] = idx;
                }
                // This is a unique enough identifier for this snapshot while it is open
                m_OpenSnapshotId = (ulong)Id.GetUnsafePtr();
            }

            /// <summary>
            /// Force completion of async callstack symbols read.
            /// Used for accurate timing when profiling snapshot loading,
            /// and to prevent concurrent AsyncReadManager operations on the same file.
            /// </summary>
            public void CompleteAsyncReadOperations()
            {
                // Force completion of async callstack symbols read
                var _ = callstackSymbols;
            }

            public readonly struct ReadableCallstack
            {
                public readonly string MemLabel;
                public readonly string Callstack;
                public readonly List<KeyValuePair<int, string>> FileLinkHashToFileName;
                public ReadableCallstack(string memLabel, string callstack, List<KeyValuePair<int, string>> fileLinkHashToFileName)
                {
                    MemLabel = memLabel;
                    Callstack = callstack;
                    FileLinkHashToFileName = fileLinkHashToFileName;
                }
            }

            public readonly struct CallStackInfo : IEquatable<CallStackInfo>
            {
                public readonly ulong Id;
                readonly ulong m_OpenSnapshotId;
                public readonly long Index;
                public readonly int MemoryLabelIndex;
                public readonly DynamicArrayRef<ulong> CallstackSymbols;
                // siteId is an address so 0 is an invalid site Id. However, this is handled via TryGet on IdToIndex in GetCallStackInfo
                // Checking the Index and that there is actual symbols should suffice here
                public readonly bool Valid => /* Id != NullPointerId &&*/ Index >= 0 && CallstackSymbols.IsCreated;

                public CallStackInfo(ulong id, long index, int memoryLabelIndex, DynamicArrayRef<ulong> callstackSymbols, ulong openSnapshotId)
                {
                    Id = id;
                    // ideally we'd have a build ID/GUID too for cross snapshot checks
                    m_OpenSnapshotId = openSnapshotId;
                    Index = index;
                    MemoryLabelIndex = memoryLabelIndex;
                    CallstackSymbols = callstackSymbols;
                }

                public bool Equals(CallStackInfo other)
                {
                    // Site ID is a sufficient comparison unless comparing across snapshots.
                    if (m_OpenSnapshotId == other.m_OpenSnapshotId)
                        return (Id == other.Id);

                    throw new NotImplementedException("Cross snapshot callstack equality is not implemented yet. Comparing symbol addresses is only valid for snapshots captured in the same run, otherwise it requires symbols relative to their module base addresses.");

                    // Ignoring Index and MemoryLabelIndex comparisons within the same snapshot as those are irrelevant for the sameness of the callstack
                    // though the same call stack will share the same Memory Label Identifier and index, so they would be redundant to check as well
                    // (unless someone really went out of their way in Unity's native code to make this more dynamic than it was intended).
                    // When comparing across snapshots, the Id, Index and Memlabel are meaningless for the sameness of the callstack,
                    // as they are based on the state of allocations at the time of capture, so we compare the actual callstack symbols instead.
                    // When comparing across sessions, the MemLabel for otherwise same callstacks can differ as well, but so might the list of mem labels,
                    // making the index a poor identifier. In those cases, they ought to be compared by their actual name,
                    // but that would require access to the snapshot's mem label entries cache, so we ignore the mem label for simplicity,
                    // as it is not a core part of the callstack identity. Processing label changes across snapshots is up to the caller.
                    //return CallstackSymbols.Equals(other.CallstackSymbols);
                }

                [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
                public readonly int GetHashCode(CallStackInfo obj) => obj.GetHashCode();
                [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
                public override int GetHashCode() => HashCode.Combine(m_OpenSnapshotId, Id);
            }

            public CallStackInfo GetCallStackInfo(ulong id)
            {
                if (id != SiteIdNullPointer && IdToIndex.TryGetValue(id, out var index))
                    return new CallStackInfo(id, index, MemoryLabelIndex[index], callstackSymbols[index], m_OpenSnapshotId);
                return new CallStackInfo(id, -1, -1, new DynamicArrayRef<ulong>(), m_OpenSnapshotId);
            }

            public string GetMemLabelName(CachedSnapshot snapshot, SourceIndex nativeAllocationIndex)
            {
                if (Count <= 0 || !nativeAllocationIndex.Valid || nativeAllocationIndex.Id is not SourceIndex.SourceId.NativeAllocation)
                    return null;
                var siteId = snapshot.NativeAllocations.AllocationSiteId[nativeAllocationIndex.Index];
                var memLabelIndex = GetMemLabel(siteId);

                string memLabelName = memLabelIndex.Valid ? snapshot.NativeMemoryLabels.MemoryLabelName[memLabelIndex.Index] : memLabelIndex.GetName(snapshot);
                return memLabelName;
            }

            static readonly SourceIndex k_FakeNoCallstackLabelIndex = new SourceIndex(SourceIndex.SourceId.None, (long)SourceIndex.SpecialNoneCase.NoCallstackMemLabel);
            static readonly SourceIndex k_FakeInvalidlyLabelIndex = new SourceIndex(SourceIndex.SourceId.None, (long)SourceIndex.SpecialNoneCase.UnknownMemLabel);
            public SourceIndex GetMemLabel(ulong siteId)
            {
                if (siteId == NativeAllocationSiteEntriesCache.SiteIdNullPointer
                    || !IdToIndex.TryGetValue(siteId, out var siteIndex))
                    siteIndex = -1;
                var memLabelIndex = siteIndex >= 0 ? MemoryLabelIndex[siteIndex] : -1;
                return memLabelIndex switch
                {
                    CachedSnapshot.NativeMemoryLabelEntriesCache.NoCallstackMemLabelIndex => k_FakeNoCallstackLabelIndex,
                    CachedSnapshot.NativeMemoryLabelEntriesCache.InvalidMemLabelIndex => k_FakeInvalidlyLabelIndex,
                    _ => new SourceIndex(SourceIndex.SourceId.MemoryLabel, memLabelIndex),
                };
            }
            /// <summary>
            /// Returns the start of the parameter list of a demangled C++ function name, or -1 if it has none.
            /// Brackets inside template arguments, lambda names ("{lambda(int)#1}") and operator names ("operator()", "operator<<")
            /// don't start it, and neither do brackets followed by "::", as in "(anonymous namespace)::" or "Outer(int)::{lambda()#1}::".
            /// </summary>
            static int FindParameterListStart(ReadOnlySpan<char> name)
            {
                const string k_Operator = "operator";
                const string k_OperatorSymbolChars = "<>=!+-*/%^&|~[],";
                var nestingDepth = 0;
                for (var i = 0; i < name.Length; ++i)
                {
                    var c = name[i];
                    if (c == '<' || c == '{')
                    {
                        ++nestingDepth;
                    }
                    else if ((c == '>' || c == '}') && nestingDepth > 0)
                    {
                        --nestingDepth;
                    }
                    else if (c == 'o' && (i == 0 || name[i - 1] == ':') && name.Slice(i).StartsWith(k_Operator))
                    {
                        var operatorEnd = i + k_Operator.Length;
                        if (name.Slice(operatorEnd).StartsWith("()"))
                        {
                            operatorEnd += 2;
                        }
                        else
                        {
                            while (operatorEnd < name.Length && k_OperatorSymbolChars.IndexOf(name[operatorEnd]) >= 0)
                                ++operatorEnd;
                        }
                        i = operatorEnd - 1;
                    }
                    else if (c == '(' && nestingDepth == 0)
                    {
                        var closingBracket = FindClosingBracket(name, i);
                        if (closingBracket < 0)
                            return i > 0 ? i : -1;
                        if (i > 0 && !name.Slice(closingBracket + 1).StartsWith("::"))
                            return i;
                        i = closingBracket;
                    }
                }
                return -1;
            }

            /// <summary>
            /// Removes the "(Mono JIT Code)" prefix and the following "[File.cs:12]" source location or "(wrapper ...)" marker from a macOS managed frame,
            /// e.g. " (Mono JIT Code) [File.cs:12] Namespace.Type:Method (params)", so that only "Namespace.Type:Method (params)" remains.
            /// Frames without the prefix are returned trimmed but otherwise unchanged.
            /// </summary>
            static ReadOnlySpan<char> StripManagedFramePrefix(ReadOnlySpan<char> name)
            {
                const string k_JitPrefix = "(Mono JIT Code)";
                name = name.TrimStart();
                if (!name.StartsWith(k_JitPrefix.AsSpan(), StringComparison.Ordinal))
                    return name;
                name = name.Slice(k_JitPrefix.Length).TrimStart();
                if (name.Length > 0 && name[0] == '[')
                {
                    var end = name.IndexOf(']');
                    if (end > 0)
                        name = name.Slice(end + 1).TrimStart();
                }
                else if (name.StartsWith("(wrapper".AsSpan(), StringComparison.Ordinal))
                {
                    var end = FindClosingBracket(name, 0);
                    if (end > 0)
                        name = name.Slice(end + 1).TrimStart();
                }
                return name;
            }

            static int FindClosingBracket(ReadOnlySpan<char> name, int openingBracket)
            {
                var depth = 0;
                for (var i = openingBracket; i < name.Length; ++i)
                {
                    if (name[i] == '(')
                        ++depth;
                    else if (name[i] == ')' && --depth == 0)
                        return i;
                }
                return -1;
            }

            const string k_UnknownFrame = "<unknown>";

            /// <summary>
            /// Parses one native callstack symbol entry and appends a formatted, human-readable
            /// line to <paramref name="stringBuilder"/>.
            /// <para>
            /// When <paramref name="clickableCallStacks"/> is <c>true</c> and a source location
            /// is present, the line is wrapped in a UIToolkit rich-text
            /// <c>&lt;link="href='…' line='…'"&gt;</c> tag.
            /// <see cref="SelectedItemDetailsPanel.OnDescriptionLabelLinkSelected"/> handles
            /// <see cref="PointerDownLinkTagEvent"/> on the label and reads both attributes from
            /// <c>evt.linkID</c>: it parses <c>line</c> as the line number, and resolves <c>href</c>
            /// either as a plain file path (when <paramref name="fileLinkHashToFileName"/> is
            /// <c>null</c>) or as an <c>int</c> hash key into
            /// <see cref="SelectedItemDetailsPanel.AddLinkHashToLinkText"/>'s registry.
            /// Left-click opens the file at the line via
            /// <see cref="InternalEditorUtility.TryOpenErrorFileFromConsole"/> (falling back to
            /// <see cref="Application.OpenURL"/>); right-click shows a copy-path context menu.
            /// </para>
            /// <para>
            /// To stay within UIToolkit TextCore's tag-length limit (128 chars in Unity 2022,
            /// 256 in Unity 6+) supply <paramref name="fileLinkHashToFileName"/>: the <c>href</c>
            /// attribute is then set to <c>fileName.GetHashCode()</c> instead of the full path.
            /// After displaying the resulting text in a UI element, pass every entry in the list
            /// to <see cref="SelectedItemDetailsPanel.AddLinkHashToLinkText"/> (must be called on
            /// the main thread) so the click handler can resolve the hash back to the real path.
            /// </para>
            /// </summary>
            /// <param name="symbols">Symbol table containing the readable stack-trace strings, keyed by symbol address via <see cref="NativeCallstackSymbolEntriesCache.SymbolToIndex"/>.</param>
            /// <param name="targetSymbol">Address of the symbol to look up and format.</param>
            /// <param name="stringBuilder">Receives the formatted line.</param>
            /// <param name="fileLinkHashToFileName">
            /// Accumulates <c>(hash, fullPath)</c> pairs when <paramref name="clickableCallStacks"/>
            /// is <c>true</c>. Pass <c>null</c> to embed the raw file path directly in the link
            /// (risks hitting the TextCore tag-length limit). After adding the text to the UI,
            /// register every entry with <see cref="SelectedItemDetailsPanel.AddLinkHashToLinkText"/>.
            /// </param>
            /// <param name="simplifyCallStacks">Hides symbol addresses and drops unsymbolicated lines. Populate from <see cref="MemoryProfilerSettings.AddressInCallStacks"/>.</param>
            /// <param name="clickableCallStacks">Emits rich-text link tags. Populate from <see cref="MemoryProfilerSettings.ClickableCallStacks"/>.</param>
            /// <param name="terminateWithLineBreak">Appends a newline after the line. Pass <c>false</c> when building a single-line summary (e.g. for tree-view nodes).</param>
            /// <param name="isProSkin">
            /// Controls the link colour: <c>true</c> → <c>#40a0ff</c> (dark skin),
            /// <c>false</c> → <c>#0000FF</c> (light skin). Only has an effect when
            /// <paramref name="clickableCallStacks"/> is <c>true</c>. Must be captured from
            /// <see cref="EditorGUIUtility.isProSkin"/> on the main thread before any background
            /// processing, since <see cref="EditorGUIUtility"/> is not accessible off the main thread.
            /// </param>
            public void AppendCallstackLine(NativeCallstackSymbolEntriesCache symbols, ulong targetSymbol, StringBuilder stringBuilder,
                List<KeyValuePair<int, string>> fileLinkHashToFileName = null, bool simplifyCallStacks = true, bool clickableCallStacks = true, bool terminateWithLineBreak = true, bool isProSkin = true)
            {
                if (symbols.SymbolToIndex.TryGetValue(targetSymbol, out var symbolIdx))
                {
                    // Format of symbols is: "0x0000000000000000 (Unity) OptionalNativeNamespace::NativeClass<PotentialTemplateType>::NativeMethod (at C:/Path/To/CPPorHeaderFile.h:428)\n"
                    // or "0x0000000000000000 (Unity) Managed.Namespace.List.ClassName:MethodName (parametertypes,separated,by,comma) (at C:/Path/To/CSharpFile.cs:13)\n"
                    // or "0x0000000000000000 (KERNEL32) BaseThreadInitThunk\n"
                    // or "0x0000000000000000 ((<unknown>)) \n"
                    try
                    {
                        var symbol = symbols.ReadableStackTrace[symbolIdx].AsSpan();

                        // Linux (libunwind) format: " #NN Namespace::Class::Method(param, types)\n" - no address, module or file info.
                        // Keep the method name and drop the parameter list, matching what the Windows path below produces.
                        var trimmed = symbol.TrimStart(' ');
                        if (trimmed.Length > 1 && trimmed[0] == '#')
                        {
                            var nameStart = trimmed.IndexOf(' ');
                            var name = nameStart > 0 ? trimmed.Slice(nameStart + 1) : ReadOnlySpan<char>.Empty;
                            var lineBreak = name.IndexOf('\n');
                            if (lineBreak >= 0)
                                name = name.Slice(0, lineBreak);
                            name = name.Trim();
                            if (name.IsEmpty)
                                name = k_UnknownFrame.AsSpan();
                            else if (simplifyCallStacks)
                            {
                                name = StripManagedFramePrefix(name);
                                var parameterListStart = FindParameterListStart(name);
                                if (parameterListStart > 0)
                                    name = name.Slice(0, parameterListStart).TrimEnd();
                            }
                            stringBuilder.Append(name);
                            if (terminateWithLineBreak)
                                stringBuilder.Append('\n');
                            return;
                        }

                        var firstCharIndexOfAssemblyName = symbol.IndexOf('(');
                        if (firstCharIndexOfAssemblyName > 0)
                        {
                            if (symbol[firstCharIndexOfAssemblyName + 1] == '(')
                            {
                                if (simplifyCallStacks)
                                    stringBuilder.AppendLine(k_UnknownFrame);
                                else
                                    stringBuilder.Append(symbol);
                                return;
                            }
                            if (!simplifyCallStacks)
                            {
                                var address = symbol.Slice(0, firstCharIndexOfAssemblyName);
                                stringBuilder.Append(address);
                            }
                            symbol = symbol.Slice(firstCharIndexOfAssemblyName);
                        }
                        var lastCharIndexOfMethodName = symbol.LastIndexOf('(');
                        if (lastCharIndexOfMethodName <= 0)
                        {
                            if (!terminateWithLineBreak)
                            {
                                var indexOfLineBreak = symbol.IndexOf('\n');
                                if (indexOfLineBreak > 0)
                                    symbol = symbol.Slice(0, indexOfLineBreak);
                            }
                            stringBuilder.Append(symbol);
                            return;
                        }
                        var methodName = symbol.Slice(0, lastCharIndexOfMethodName);
                        symbol = symbol.Slice(lastCharIndexOfMethodName);

                        stringBuilder.Append(methodName);

                        const string k_FileNamePrefix = "(at ";

                        var fileNameStart = symbol.IndexOf(k_FileNamePrefix) + k_FileNamePrefix.Length;
                        var fileNameEndIndex = symbol.LastIndexOf(':');
                        var fileNameLength = fileNameEndIndex - fileNameStart;
                        if (clickableCallStacks && fileNameLength > 0)
                        {
                            var fileName = symbol.Slice(fileNameStart, fileNameLength).ToString();
                            var lineNumberEndIndex = symbol.LastIndexOf(')');
                            var lineNumberChars = symbol.Slice(fileNameEndIndex + 1, lineNumberEndIndex - fileNameEndIndex - 1);

                            if (!int.TryParse(lineNumberChars, out var lineNumber))
                                lineNumber = 0;

                            if (fileLinkHashToFileName != null)
                            {
                                // TextCore htlm tags have a character limit of 128 in Unity 2022 and 256 in Unity 6+,
                                // so putting the full file path as the link might break. Using a hash also means less chars wasted.
                                var fileNameHash = fileName.GetHashCode();
                                fileLinkHashToFileName.Add(new KeyValuePair<int, string>(fileNameHash, fileName));

                                stringBuilder.AppendFormat("\t(at <link=\"href='{0}' line='{1}'\"><color={3}><u>{2}:{1}</u></color></link>){4}", fileNameHash, lineNumber, fileName, isProSkin ? "#40a0ff" : "#0000FF", terminateWithLineBreak ? '\n' : "");
                            }
                            else
                            {
                                stringBuilder.AppendFormat("\t(at <link=\"href='{0}' line='{1}'\"><color={3}><u>{2}:{1}</u></color></link>){4}", fileName, lineNumber, fileName, isProSkin ? "#40a0ff" : "#0000FF", terminateWithLineBreak ? '\n' : "");
                            }
                        }
                        else
                        {
                            if (!terminateWithLineBreak)
                            {
                                var indexOfLineBreak = symbol.IndexOf('\n');
                                if (indexOfLineBreak > 0)
                                    symbol = symbol.Slice(0, indexOfLineBreak);
                            }
                            stringBuilder.Append(symbol);
                        }
                    }
                    catch (Exception)
                    {
                        stringBuilder.AppendLine(symbols.ReadableStackTrace[symbolIdx]);
                    }
                }
                else
                {
                    stringBuilder.AppendLine(k_UnknownFrame);
                }
            }

            public void AppendCallstack(NativeCallstackSymbolEntriesCache symbols, DynamicArrayRef<ulong> callstackSymbols, StringBuilder stringBuilder,
                List<KeyValuePair<int, string>> fileLinkHashToFileName = null, bool simplifyCallStacks = true, bool clickableCallStacks = true, bool isProSkin = true)
            {
                var unresolvedFrameCount = 0L;
                for (long i = 0; i < callstackSymbols.Count; ++i)
                {
                    ulong targetSymbol = callstackSymbols[i];
                    if (simplifyCallStacks && symbols.IsUnresolvedSymbol(targetSymbol))
                    {
                        ++unresolvedFrameCount;
                        continue;
                    }
                    AppendCallstackLine(symbols, targetSymbol, stringBuilder, fileLinkHashToFileName, simplifyCallStacks, clickableCallStacks, isProSkin: isProSkin);
                }
                // An empty call stack would be dropped from the Selected Item Details, along with the option to show the unsimplified one.
                if (unresolvedFrameCount > 0 && unresolvedFrameCount == callstackSymbols.Count)
                    stringBuilder.AppendLine(k_UnknownFrame);
            }

            /// <summary>
            /// Convenience overload that resolves an allocation-site <paramref name="id"/> to its
            /// cache index before calling <see cref="GetReadableCallstack"/>. Must be called on
            /// the main thread because it uses <see cref="EditorGUIUtility.isProSkin"/> directly.
            /// Returns an empty <see cref="ReadableCallstack"/> when <paramref name="id"/> is not found.
            /// </summary>
            public ReadableCallstack GetReadableCallstackForId(NativeMemoryLabelEntriesCache memLabels, NativeCallstackSymbolEntriesCache symbols, ulong id)
            {
                var entryIdx = IdToIndex.GetValueOrDefault(id, -1);
                return entryIdx < 0 ? new ReadableCallstack(string.Empty, string.Empty, null) : GetReadableCallstack(memLabels, symbols, entryIdx, isProSkin: EditorGUIUtility.isProSkin);
            }

            /// <summary>
            /// Builds a human-readable callstack string for the allocation site at cache index
            /// <paramref name="idx"/> by calling <see cref="AppendCallstackLine"/> for each
            /// symbol in the site's symbol list.
            /// <para>
            /// When <paramref name="clickableCallStacks"/> is <c>true</c>, the returned
            /// <see cref="ReadableCallstack.FileLinkHashToFileName"/> list contains one
            /// <c>(hash, fullPath)</c> pair per source location. After displaying the callstack
            /// text in a UI element, pass every entry to
            /// <see cref="SelectedItemDetailsPanel.AddLinkHashToLinkText"/> so that
            /// <see cref="SelectedItemDetailsPanel.OnDescriptionLabelLinkSelected"/> can resolve
            /// hashes back to file paths when the user clicks a link.
            /// </para>
            /// </summary>
            /// <param name="isProSkin">See <see cref="AppendCallstackLine"/> — must be captured from <see cref="EditorGUIUtility.isProSkin"/> on the main thread before any background processing.</param>
            public ReadableCallstack GetReadableCallstack(NativeMemoryLabelEntriesCache memLabels, NativeCallstackSymbolEntriesCache symbols, long idx, bool simplifyCallStacks = true, bool clickableCallStacks = true, bool isProSkin = true)
            {
                var stringBuilder = new StringBuilder();

                var callstackSymbols = this.callstackSymbols[idx];
                var fileLinkHashToFileName = new List<KeyValuePair<int, string>>((int)callstackSymbols.Count);
                AppendCallstack(symbols, callstackSymbols, stringBuilder, fileLinkHashToFileName, simplifyCallStacks, clickableCallStacks, isProSkin);

                return new ReadableCallstack(GetMemLabelName(memLabels, MemoryLabelIndex[idx]),
                    stringBuilder.ToString(), fileLinkHashToFileName);
            }

            static readonly string[] k_AllocatorFramePrefixes =
            {
                "CallstacksTracker::", "MemoryProfiler::", "MemoryManager::", "core::", "std::",
                "operator new", "operator delete", "malloc", "realloc", "calloc", "memalign", "posix_memalign", "aligned_alloc",
                "_aligned_", "mi_", "_mi_", "je_",
                "BatchAllocator::", "stl_allocator<", "AllocatorTraitsImpl<", "AutoLabelConstructor<", "NewWithLabelConstructor<",
            };

            /// <summary>
            /// True for the frames of a call stack that only exist to perform the allocation, such as the memory manager, malloc and container growth.
            /// </summary>
            internal static bool IsAllocatorFrame(ReadOnlySpan<char> frameName)
            {
                foreach (var prefix in k_AllocatorFramePrefixes)
                {
                    if (frameName.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
                        return true;
                }
                return false;
            }

            /// <summary>
            /// Reduces a formatted call stack line to the plain method name, without module, parameter list or source location.
            /// </summary>
            internal static string ExtractFrameName(ReadOnlySpan<char> formattedLine)
            {
                var name = formattedLine;
                var lineBreak = name.IndexOf('\n');
                if (lineBreak >= 0)
                    name = name.Slice(0, lineBreak);
                var sourceLocation = name.IndexOf("(at ".AsSpan(), StringComparison.Ordinal);
                if (sourceLocation > 0)
                    name = name.Slice(0, sourceLocation);
                name = name.Trim();
                if (name.Length > 0 && name[0] == '(')
                {
                    var moduleEnd = name.IndexOf(')');
                    if (moduleEnd > 0 && moduleEnd + 1 < name.Length && name[moduleEnd + 1] == ' ')
                        name = name.Slice(moduleEnd + 1).TrimStart();
                }
                var parameterListStart = FindParameterListStart(name);
                if (parameterListStart > 0)
                    name = name.Slice(0, parameterListStart);
                return name.Trim().ToString();
            }

            /// <summary>
            /// The name of the first frame of the call stack at cache index <paramref name="idx"/> that is not allocator code,
            /// or <c>null</c> if there is none.
            /// </summary>
            public string GetFirstNonAllocatorFrameName(NativeCallstackSymbolEntriesCache symbols, long idx) =>
                GetFirstNonAllocatorFrameName(symbols, callstackSymbols[idx]);

            internal string GetFirstNonAllocatorFrameName(NativeCallstackSymbolEntriesCache symbols, DynamicArrayRef<ulong> callstackSymbols)
            {
                var stringBuilder = new StringBuilder();
                for (long i = 0; i < callstackSymbols.Count; ++i)
                {
                    var symbol = callstackSymbols[i];
                    if (symbols.IsUnresolvedSymbol(symbol))
                        continue;
                    stringBuilder.Clear();
                    AppendCallstackLine(symbols, symbol, stringBuilder, null, simplifyCallStacks: true, clickableCallStacks: false, terminateWithLineBreak: false);
                    var name = ExtractFrameName(stringBuilder.ToString().AsSpan());
                    if (name.Length > 0 && !IsAllocatorFrame(name.AsSpan()))
                        return name;
                }
                return null;
            }

            public static string GetMemLabelName(NativeMemoryLabelEntriesCache memLabels, int memLabelIndex) => memLabelIndex switch
            {
                CachedSnapshot.NativeMemoryLabelEntriesCache.NoCallstackMemLabelIndex => CachedSnapshot.NoCallstackMemlabelName,
                CachedSnapshot.NativeMemoryLabelEntriesCache.InvalidMemLabelIndex => CachedSnapshot.UnknownMemlabelName,
                _ => memLabels.MemoryLabelName[memLabelIndex],
            };


            public void Dispose()
            {
                Id.Dispose();
                MemoryLabelIndex.Dispose();
                if (m_callstackSymbolsReadOp.IsCreated)
                {
                    // Dispose the read operation first to abort it ...
                    m_callstackSymbolsReadOp.Dispose();
                    // ... before disposing the result, as otherwise we'd sync on a pending read op.
                    callstackSymbols.Dispose();
                    m_callstackSymbolsReadOp = default;
                }
                Count = 0;
            }
        }

    }
}
