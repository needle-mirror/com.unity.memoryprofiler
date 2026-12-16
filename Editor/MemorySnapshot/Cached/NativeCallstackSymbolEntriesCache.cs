using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.MemoryProfiler.Editor.Containers;
using Unity.MemoryProfiler.Editor.Format.QueriedSnapshot;

namespace Unity.MemoryProfiler.Editor
{
    internal partial class CachedSnapshot
    {
        public class NativeCallstackSymbolEntriesCache : IDisposable
        {
            public long Count;
            public DynamicArray<ulong> Symbol = default;
            public string[] ReadableStackTrace;
            public Dictionary<ulong, long> SymbolToIndex;

            public NativeCallstackSymbolEntriesCache(ref IFileReader reader)
            {
                Count = reader.GetEntryCount(EntryType.NativeCallstackSymbol_Symbol);
                ReadableStackTrace = new string[Count];

                if (Count == 0)
                {
                    SymbolToIndex = new Dictionary<ulong, long>();
                    return;
                }

                Symbol = reader.Read(EntryType.NativeCallstackSymbol_Symbol, 0, Count, Allocator.Persistent).Result.Reinterpret<ulong>();
                SymbolToIndex = new Dictionary<ulong, long>((int)Count);
                for (long idx = 0; idx < Count; idx++)
                {
                    SymbolToIndex[Symbol[idx]] = idx;
                }
                using (DynamicArray<byte> tmp = new DynamicArray<byte>(0, Allocator.TempJob))
                {
                    var tmpSize = reader.GetSizeForEntryRange(EntryType.NativeCallstackSymbol_ReadableStackTrace, 0, Count);
                    tmp.Resize(tmpSize, false);
                    reader.Read(EntryType.NativeCallstackSymbol_ReadableStackTrace, tmp, 0, Count);
                    ConvertDynamicArrayByteBufferToManagedArray(tmp, ref ReadableStackTrace);
                }
            }

            const string k_UnresolvedFrameNameMacOS = "???";

            /// <summary>
            /// True for a frame that the backtrace could not symbolicate. On macOS, these are formatted as " #0 ???\n",
            /// or without any name (" #0 \n") for frames such as the ones of managed code.
            /// </summary>
            public static bool IsUnresolvedFrame(ReadOnlySpan<char> readableStackTrace)
            {
                var frame = readableStackTrace.Trim();
                if (frame.Length == 0)
                    return false;
                if (frame[0] != '#')
                {
                    var moduleStart = frame.IndexOf('(');
                    return moduleStart > 0 && moduleStart + 1 < frame.Length && frame[moduleStart + 1] == '(';
                }
                var nameStart = frame.IndexOf(' ');
                if (nameStart < 0)
                    return true;
                var name = frame.Slice(nameStart + 1).Trim();
                return name.IsEmpty || name.SequenceEqual(k_UnresolvedFrameNameMacOS.AsSpan());
            }

            public bool IsUnresolvedSymbol(ulong symbol)
                => !SymbolToIndex.TryGetValue(symbol, out var symbolIdx) || IsUnresolvedFrame(ReadableStackTrace[symbolIdx]);

            public void Dispose()
            {
                Count = 0;
                Symbol.Dispose();
                ReadableStackTrace = null;
            }
        }

    }
}
