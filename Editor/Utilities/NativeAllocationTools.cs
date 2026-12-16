using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Profiling;
using static Unity.MemoryProfiler.Editor.CachedSnapshot;
#if LIFECYCLE_APIS_AVAILABLE
using Unity.Scripting.LifecycleManagement;
#endif

namespace Unity.MemoryProfiler.Editor
{
#if LIFECYCLE_APIS_AVAILABLE
    [NoAutoStaticsCleanup]
#endif
    internal static class NativeAllocationTools
    {
        [MethodImpl(MethodImplementationHelper.AggressiveInlining)]
        public static string FormatAllocationAddress(SourceIndex nativeAllocation, CachedSnapshot snapshot)
        {
            // the trailing space helps in case a reference adds type and field info to this
            return string.Format("[0x{0:X16}] ", snapshot.NativeAllocations.Address[nativeAllocation.Index]);
        }

        // This marker is used in performance tests. Adjust the Performance tests if you change the marker or its usage.
        // TODO: Adjust Perf tests to actually use this
        public const string ProduceNativeAllocationMarkerName = "NativeAllocationTools.ProduceNativeAllocationName";
        static readonly ProfilerMarker s_ProduceNativeAllocationId = new ProfilerMarker(ProduceNativeAllocationMarkerName);

        internal static string ProduceNativeAllocationName(SourceIndex nativeAllocation, CachedSnapshot snapshot, bool truncateTypeNames = true)
        {
            using var marker = s_ProduceNativeAllocationId.Auto();
            // Check cache first (populated before heap bytes are unloaded)
            if (snapshot.TableEntryNames?.TryGetNativeAllocationName(nativeAllocation.Index, out var cached) == true)
                return cached;

            // If heap bytes are available, compute the name
            if (snapshot.ManagedHeapSections.HeapBytesLoaded
                && snapshot.CrawledData.ConnectionsToMappedToSourceIndex.TryGetValue(nativeAllocation, out var references))
            {
                return ProduceNativeAllocationNameInternal(nativeAllocation, snapshot, ref references, truncateTypeNames);
            }

            // Heap bytes unloaded and not in cache - return basic name
            return FormatAllocationAddress(nativeAllocation, snapshot);
        }

        /// <summary>
        /// Internal method that computes the native allocation name from managed references.
        /// Requires heap bytes to be loaded.
        /// </summary>
        internal static string ProduceNativeAllocationNameInternal(SourceIndex nativeAllocation, CachedSnapshot snapshot, ref UnsafeList<int> references, bool truncateTypeNames = true)
        {
            string name = FormatAllocationAddress(nativeAllocation, snapshot);
            for (int i = 0; i < references.Length; i++)
            {
                var connection = snapshot.CrawledData.Connections[references[i]];
                var fieldName = GetFieldName(connection, snapshot, truncateTypeNames);
                if (fieldName != null)
                {
                    name += fieldName;
                    break;
                }
            }
            return name;
        }

        internal static string GetFieldName(ManagedConnection connection, CachedSnapshot snapshot, bool truncateTypeNames)
        {
            if (connection.FieldFrom >= -1 || connection.ArrayIndexFrom >= 0)
            {
                var holdingObject = ObjectConnection.GetManagedReferenceSource(snapshot, connection);
                switch (holdingObject.displayObject.dataType)
                {
                    case ObjectDataType.Unknown:
                        break;
                    case ObjectDataType.Type:
                    case ObjectDataType.Value:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.Object:
                    case ObjectDataType.ReferenceObject:
                        return holdingObject.GetFieldDescription(snapshot, truncateTypeNames: truncateTypeNames);
                    case ObjectDataType.Array:
                    case ObjectDataType.ReferenceArray:
                        return holdingObject.displayObject.GenerateArrayDescription(snapshot, truncateTypeNames);
                    case ObjectDataType.NativeObject:
                    case ObjectDataType.NativeAllocation:
                    case ObjectDataType.GCHandle:
                    default:
                        break;
                }
            }
            return null;
        }
    }

#if LIFECYCLE_APIS_AVAILABLE
    [NoAutoStaticsCleanup]
#endif
    internal static class AllocationRootNameUtility
    {
        public const char AreaObjectSeparator = ':';

        public static string Compose(string areaName, string objectName) => string.Concat(areaName, AreaObjectSeparator, objectName);

        /// <summary>
        /// Checks a stored "Area:Object", "Area:" or "Area" key against a root without parsing the key,
        /// so colons inside either name (e.g. '::') stay unambiguous.
        /// </summary>
        public static bool Matches(string key, string areaName, string objectName)
        {
            if (key == areaName)
                return true;
            if (key.Length <= areaName.Length || key[areaName.Length] != AreaObjectSeparator
                || string.CompareOrdinal(key, 0, areaName, 0, areaName.Length) != 0)
                return false;
            var objectStart = areaName.Length + 1;
            return key.Length == objectStart
                || (key.Length - objectStart == objectName.Length && string.CompareOrdinal(key, objectStart, objectName, 0, objectName.Length) == 0);
        }

        static bool IsHierarchySeparator(char c) => c == '.' || c == '/';

        /// <summary>
        /// Whether the name contains a '.' or '/' outside of &lt;&gt;, () and [].
        /// </summary>
        public static bool ContainsHierarchySeparator(string name) => !string.IsNullOrEmpty(name) && FindSeparator(name, 0) >= 0;

        static int FindSeparator(string name, int startIndex)
        {
            var depth = 0;
            for (var i = startIndex; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '<' || c == '(' || c == '[')
                    depth++;
                else if (c == '>' || c == ')' || c == ']')
                    depth = depth > 0 ? depth - 1 : 0;
                else if (depth == 0 && IsHierarchySeparator(c))
                    return i;
            }
            return -1;
        }

        static int SkipSeparators(string name, int startIndex)
        {
            while (startIndex < name.Length && IsHierarchySeparator(name[startIndex]))
                startIndex++;
            return startIndex;
        }

        /// <summary>
        /// Enumerates the non-empty segments of a name split on '.' and '/' outside of &lt;&gt;, () and [].
        /// A name without any segments (e.g. "..") is yielded whole.
        /// </summary>
        public static HierarchySegments SplitHierarchy(string name) => new HierarchySegments(name);

        public struct HierarchySegments : IEnumerable<string>, IEnumerator<string>
        {
            readonly string m_Name;
            int m_Position;
            bool m_Finished;

            public HierarchySegments(string name)
            {
                m_Name = name;
                m_Position = 0;
                m_Finished = false;
                Current = null;
                IsLast = false;
            }

            public string Current { get; private set; }

            public bool IsLast { get; private set; }

            public HierarchySegments GetEnumerator() => this;

            IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            object IEnumerator.Current => Current;

            public void Reset()
            {
                m_Position = 0;
                m_Finished = false;
                Current = null;
                IsLast = false;
            }

            public void Dispose() { }

            public bool MoveNext()
            {
                if (m_Finished)
                    return false;

                var start = SkipSeparators(m_Name, m_Position);
                if (start >= m_Name.Length)
                {
                    m_Finished = true;
                    if (m_Position != 0)
                        return false;
                    Current = m_Name;
                    IsLast = true;
                    return true;
                }

                var separator = FindSeparator(m_Name, start);
                var end = separator >= 0 ? separator : m_Name.Length;
                Current = start == 0 && separator < 0 ? m_Name : m_Name.Substring(start, end - start);
                m_Position = end;
                IsLast = SkipSeparators(m_Name, end) >= m_Name.Length;
                m_Finished = IsLast;
                return true;
            }
        }
    }
}
