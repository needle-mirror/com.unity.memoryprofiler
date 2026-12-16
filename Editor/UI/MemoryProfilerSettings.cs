using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Unity.MemoryProfiler.Editor.UI;
using Unity.Profiling.Memory;
using UnityEditor;
using UnityEngine;
#if LIFECYCLE_APIS_AVAILABLE
using Unity.Scripting.LifecycleManagement;
#endif
[assembly: InternalsVisibleTo("Unity.MemoryProfiler.Editor.MemoryProfilerModule")]

namespace Unity.MemoryProfiler.Editor
{
#if LIFECYCLE_APIS_AVAILABLE
    [NoAutoStaticsCleanup]
#endif
    internal static class MemoryProfilerSettings
    {
        // Opt-out Dialog keys:
        public const string HeapWarningWindowOptOutKey = "Unity.MemoryProfiler.HeapWarningPopup";
        public const string PingSelectFilterRelaxationOptOutKey = "Unity.MemoryProfiler.PingSelectFilterRelaxationPopup";
        public const string CaptureEditorAfterTargetResetOptOutKey = "Unity.MemoryProfiler.CaptureEditorAfterTargetResetPopup";

        const string k_LastImportPathPrefKey = "Unity.MemoryProfiler.Editor.MemoryProfilerLastImportPath";
        const string k_SnapshotPathEditorPerf = "Unity.MemoryProfiler.Editor.MemorySnapshotStoragePath";
        const string k_MemoryProfilerPackageOverridesMemoryModuleUIEditorPerf = "Unity.MemoryProfiler.Editor.MemoryProfilerPackageOverridesMemoryModuleUI";
        const string k_DefaultPath = "./MemoryCaptures";
        const string k_TruncateTypes = "Unity.MemoryProfiler.Editor.MemoryProfilerTruncateTypes";
        const string k_ClickableCallStacks = "Unity.MemoryProfiler.Editor.MemoryProfilerClickableCallStacks";
        const string k_AddressInCallStacks = "Unity.MemoryProfiler.Editor.MemoryProfilerAddressInCallStacks";
        const string k_ShowAllocationAddressesInCallStacks = "Unity.MemoryProfiler.Editor.MemoryProfilerShowAllocationAddressesInCallStacks";
        const string k_DefaultCopyOptionKey = "Unity.MemoryProfiler.Editor.DefaultCopySelectedItemTitleOption";
        const string k_ShowReservedMemoryBreakdown = "Unity.MemoryProfiler.Editor.ShowReservedMemoryBreakdown";
        const string k_ShowMemoryMapView = "Unity.MemoryProfiler.Editor.ShowMemoryMapView";
        const string k_SortReferencesWithDifferentRootLast = "Unity.MemoryProfiler.Editor.SortReferencesWithDifferentRootLast";
        const string k_ShowTotalImpactInPotentialSavings = "Unity.MemoryProfiler.Editor.ShowTotalImpactInPotentialSavings";
        const string k_ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocationsKey = "Unity.MemoryProfiler.Editor.ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations";
        const string k_SnapshotCaptureFlagsKey = "Unity.MemoryProfiler.Editor.MemoryProfilerSnapshotCaptureFlags.v2"; // upgraded to v2 because the default changed
        const string k_SnapshotCaptureCaptureWithScreenshot = "Unity.MemoryProfiler.Editor.MemoryProfilerSnapshotCaptureWithScreenshot";
        const string k_SnapshotGCCollectWhenCapturingEditor = "Unity.MemoryProfiler.Editor.MemoryProfilerSnapshotGCCollectWhenCapturingEditor";
        const string k_CloseSnapshotsWhenCapturingEditor = "Unity.MemoryProfiler.Editor.MemoryProfilerCloseSnapshotsWhenCapturingEditor";
        const string k_ObjectDetailsReferenceSectionVisibleKey = "Unity.MemoryProfiler.Editor.MemoryProfilerObjectDetailsReferenceSectionVisibility";
        const string k_ObjectDetailsReferenceSectionSizeKey = "Unity.MemoryProfiler.Editor.MemoryProfilerObjectDetailsReferenceSectionSize";
        const string k_AllocationRootsToSplitKey = "Unity.MemoryProfiler.Editor.AllTrackedMemoryModelBuilder.AllocationRootsToSplit";

        public static event Action TruncateStateChanged;
        public static event Action SortReferencesWithDifferentRootLastChanged;
        public static event Action SnapshotStoragePathChanged;
        public static event Action ShowTotalImpactInPotentialSavingsChanged;
        public static event Action ShowMemoryMapViewChanged;

        /// <summary>
        /// There are some things that only make sense for those with access to Unity's source code, like internal Engineers, Unity QA and customers with source code access.
        /// Use this to make it easier to spot these use cases.
        /// </summary>
        public static bool InternalMode;

        /// <summary>
        /// Allocations in the All of Memory table under Native > Sub Systems > Unrooted > Unrooted are bugs in Unity's C++ code.
        /// To make it easier to analyze and fix these, internal developer nee to be able to see these split out by allocation.
        /// Together with native callstack recording getting enabled in MemoryProfiler.h via the define ENABLE_STACKS_ON_ALL_ALLOCS
        /// (or for 6000.3 or newer and using the commandline option `-enable-memoryprofiler-callstacks`), they can be analyzed and fixed.
        ///
        /// Non-Source-Code-Users pre Unity 6000.3 can usually not do too much about these and don't benefit much from these being split out and called out as bugs.
        /// That said, after we've done wider sweeps to resolve these issues in the code base, we can consider enabling these for everyone to make it easier to catch stray allocations that escape us.
        /// </summary>
        public static bool EnableUnrootedAllocationBreakdown(CachedSnapshot cachedSnapshot) => InternalMode || cachedSnapshot.NativeAllocationSites.Count > 0
            || (cachedSnapshot.MetaData?.UnityVersionEqualOrNewer(6000, 3) ?? false);

        [InitializeOnLoadMethod, RuntimeInitializeOnLoadMethod]
        static void RuntimeInitialize()
        {
            InternalMode = Unsupported.IsDeveloperMode() || Unsupported.IsDeveloperBuild();

            FeatureFlags.EnableDynamicAllocationBreakdown_2024_10 = InternalMode;
            FeatureFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace = ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations;
        }

#if LIFECYCLE_APIS_AVAILABLE
        [NoAutoStaticsCleanup]
#endif
        internal static class FeatureFlags
        {
            // For By Status and Path From Roots
            public static bool GenerateDataForRootsAndImpact_2025_11 { get; set; } = true;
            // Mostly for internal debugging purposes as native allocation callstacks are not yet supported without source access and this feature is mostly useless without them.
            public static bool EnableDynamicAllocationBreakdown_2024_10 { get; set; } = false;

            /// <summary>
            /// Displaying the count only makes sense once Managed references to Native allocations are crawled.
            /// </summary>
            public static bool ShowFoundReferencesForNativeAllocations_2024_10 { get; set; } = true;

            // When changing this, update Unity.MemoryProfiler.Tests.Helpers.ManagedCrawlerConsidersPointersToGCHandleHeldManagedObjects
            /// <summary>
            /// This option is on because when holding a GCHandle to an object and only having pointer fields referencing its address,
            /// those are the best hint at where that GCHandle is held, as the GCHandle field itself doesn't have a direct reference to the held object.
            /// </summary>
            public static readonly bool ManagedCrawlerConsidersPointersToGCHandleHeldManagedObjects = true;

            /// <summary>
            /// Non pointer value type fields of pointer size are considered as pointers at native memory.
            /// This is mostly done as some data in DOTS/Entities projects use non pointer fields to store the addresses of native
            /// memory. There is a chance that references found this way are bogus, but for cases where this is the only thing
            /// referencing a native allocation, it can be invaluable to see the connection, so the by-catch is worth the risk.
            ///
            /// Cases where these values would match a managed object can safely be ignored however. Unity's Boehm has precise type info
            /// so that it only considers reference fields as holding references to managed objects when crawling the heap (as opposed to on the stack,
            /// where it Boehm DOES consider such variables as potential pointers that would exclude the object from getting GC'ed).
            ///
            /// When changing this, update Unity.MemoryProfiler.Tests.Helpers.ManagedCrawlerConsidersPotentialPointersToManagedObjects
            /// </summary>
            public static bool ManagedCrawlerConsidersPotentialPointersToNativeAllocations = true;

            public static bool ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace = false;

            /// <summary>
            /// This struct is only used for the non readonly flags, to allow for burst compiling the crawler functions
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public readonly struct CrawlerFlags
            {
                [Flags]
                enum EnumCrawlerFlags : byte
                {
                    None = 0,
                    ManagedCrawlerConsidersPotentialPointersToNativeAllocations = 1 << 0,
                    ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace = 1 << 1,
                }
                readonly EnumCrawlerFlags m_Flags;

                public readonly bool ManagedCrawlerConsidersPotentialPointersToNativeAllocations =>
                    m_Flags.HasFlag(EnumCrawlerFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocations);
                public readonly bool ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace =>
                    m_Flags.HasFlag(EnumCrawlerFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace);

                public CrawlerFlags(
                    bool managedCrawlerConsidersPotentialPointersToNativeAllocations,
                    bool managedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace)
                {
                    m_Flags = EnumCrawlerFlags.None;
                    if (managedCrawlerConsidersPotentialPointersToNativeAllocations)
                        m_Flags |= EnumCrawlerFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocations;
                    if (managedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace)
                        m_Flags |= EnumCrawlerFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace;
                }
            }

            public static CrawlerFlags ConfigurableCrawlerOptions
            {
                get
                {
                    return new CrawlerFlags(
                        managedCrawlerConsidersPotentialPointersToNativeAllocations: ManagedCrawlerConsidersPotentialPointersToNativeAllocations,
                        managedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace: ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace
                    );
                }
            }
        }

        static string s_BaseSnapshotFolder;

        /// <summary>
        /// Only meant to be set by tests to override the base path away from the project directory and to a path that isolates
        /// the snapshot folder used for the tests from the actual snapshots folder in a project running the tests.
        /// </summary>
        internal static string SnapshotFolderBasePath
        {
            get
            {
                return s_BaseSnapshotFolder ?? Application.dataPath.Replace("/Assets", "");
            }
            set
            {
                if (string.IsNullOrEmpty(value))
                    s_BaseSnapshotFolder = null;
                else if (!Path.IsPathRooted(value))
                    throw new ArgumentException("The folder must be an absolute path.", nameof(value));
                else
                    s_BaseSnapshotFolder = value;
                SnapshotStoragePathChanged?.Invoke();
            }
        }

        public static string MemorySnapshotStoragePath
        {
            get
            {
                return EditorPrefs.GetString(k_SnapshotPathEditorPerf, k_DefaultPath);
            }
            set
            {
                var notify = MemorySnapshotStoragePath != value;
                EditorPrefs.SetString(k_SnapshotPathEditorPerf, value);
                if (notify)
                    SnapshotStoragePathChanged?.Invoke();
            }
        }

        public static bool UsingDefaultMemorySnapshotStoragePath() => MemorySnapshotStoragePath.Equals(k_DefaultPath, StringComparison.Ordinal);

        public static bool MemorySnapshotTruncateTypes
        {
            get
            {
                return EditorPrefs.GetBool(k_TruncateTypes);
            }
            private set
            {
                EditorPrefs.SetBool(k_TruncateTypes, value);
            }
        }

        public static bool ClickableCallStacks
        {
            get
            {
                return EditorPrefs.GetBool(k_ClickableCallStacks, true);
            }
            set
            {
                EditorPrefs.SetBool(k_ClickableCallStacks, value);
            }
        }

        public static bool AddressInCallStacks
        {
            get
            {
                return EditorPrefs.GetBool(k_AddressInCallStacks);
            }
            set
            {
                EditorPrefs.SetBool(k_AddressInCallStacks, value);
            }
        }

        public static bool ShowAllocationAddressesInCallStacks
        {
            get
            {
                return EditorPrefs.GetBool(k_ShowAllocationAddressesInCallStacks, false);
            }
            set
            {
                EditorPrefs.SetBool(k_ShowAllocationAddressesInCallStacks, value);
            }
        }

        public static SelectedItemDetailsPanel.CopyDetailsOption DefaultCopyDetailsOption
        {
            get
            {
                return (SelectedItemDetailsPanel.CopyDetailsOption)EditorPrefs.GetInt(k_DefaultCopyOptionKey,
                    (int)SelectedItemDetailsPanel.CopyDetailsOption.FullTitle);
            }
            set
            {
                EditorPrefs.SetInt(k_DefaultCopyOptionKey, (int)value);
            }
        }

        public static string LastImportPath
        {
            get
            {
                return SessionState.GetString(k_LastImportPathPrefKey, Application.dataPath);
            }
            set
            {
                SessionState.SetString(k_LastImportPathPrefKey, value);
            }
        }

        public static string AbsoluteMemorySnapshotStoragePath => ResolveAbsoluteSnapshotPath(MemorySnapshotStoragePath, SnapshotFolderBasePath);

        /// <summary>
        /// Resolves a "./" or "../" relative snapshot folder path against <paramref name="basePath"/>, which has to be an absolute path.
        /// Returns null for paths that are not relative or not valid. Paths with more "../" entries than <paramref name="basePath"/> has folders get clamped at its root, and an error is logged.
        /// </summary>
        internal static string ResolveAbsoluteSnapshotPath(string folderPath, string basePath)
        {
            var pathTokens = folderPath.Split(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (!pathTokens[0].StartsWith(".")) //ensure that we are a relative path
            {
                Debug.LogError(folderPath + " Is not a valid relative path, as it doesn't start with './' or '../'. Please change the path for memory snapshots in the Preferences.");
                return null;
            }

            var availableFolders = basePath.Substring(Path.GetPathRoot(basePath).Length)
                .Split(new[] { Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Length;
            var exceedsBasePath = false;
            foreach (var token in pathTokens)
            {
                if (token == "..")
                {
                    if (--availableFolders < 0)
                    {
                        exceedsBasePath = true;
                        availableFolders = 0;
                    }
                }
                else if (token.Length > 0 && token != ".")
                    ++availableFolders;
            }

            string res;
            try
            {
                // GetFullPath throws for invalid paths and clamps excess "../" entries at the volume root
                res = Path.GetFullPath(Path.Combine(basePath, folderPath));
            }
            catch (Exception)
            {
                Debug.LogError(folderPath + " Is not a valid relative path. Please change the path for memory snapshots in the Preferences.");
                return null;
            }

            if (exceedsBasePath)
                Debug.LogError($"The chosen relative path \"{folderPath}\" is targeting a folder higher up than the base path at \"{basePath}\" allows. Falling back to \"{res}\".");

            return res;
        }

        public static bool MemoryProfilerPackageOverridesMemoryModuleUI
        {
            get
            {
                return EditorPrefs.GetBool(k_MemoryProfilerPackageOverridesMemoryModuleUIEditorPerf, true);
            }
            set
            {
                if (value == MemoryProfilerPackageOverridesMemoryModuleUI)
                    return;
                if (value)
                    InstallUIOverride();
                else
                    UninstallUIOverride();
                EditorPrefs.SetBool(k_MemoryProfilerPackageOverridesMemoryModuleUIEditorPerf, value);
            }
        }
        public static event Action InstallUIOverride = delegate { };
        public static event Action UninstallUIOverride = delegate { };

        public static bool ShowReservedMemoryBreakdown
        {
            get
            {
                return EditorPrefs.GetBool(k_ShowReservedMemoryBreakdown, false);
            }
            set
            {
                if (value == ShowReservedMemoryBreakdown)
                    return;
                EditorPrefs.SetBool(k_ShowReservedMemoryBreakdown, value);
            }
        }

        public static bool ShowMemoryMapView
        {
            get
            {
                return EditorPrefs.GetBool(k_ShowMemoryMapView, false);
            }
            set
            {
                if (value == ShowMemoryMapView)
                    return;
                EditorPrefs.SetBool(k_ShowMemoryMapView, value);
                ShowMemoryMapViewChanged?.Invoke();
            }
        }

        public static bool SortReferencesWithDifferentRootLast
        {
            get
            {
                return EditorPrefs.GetBool(k_SortReferencesWithDifferentRootLast, false);
            }
            set
            {
                if (value == SortReferencesWithDifferentRootLast)
                    return;
                EditorPrefs.SetBool(k_SortReferencesWithDifferentRootLast, value);
                SortReferencesWithDifferentRootLastChanged?.Invoke();
            }
        }

        /// <summary>
        /// Show both exclusive and total impact in the Potential Savings widget, with the legend reporting the
        /// total. When off, it shows exclusive impact only and total impact is in the tooltips.
        /// </summary>
        public static bool ShowTotalImpactInPotentialSavings
        {
            get
            {
                return EditorPrefs.GetBool(k_ShowTotalImpactInPotentialSavings, false);
            }
            set
            {
                if (value == ShowTotalImpactInPotentialSavings)
                    return;
                EditorPrefs.SetBool(k_ShowTotalImpactInPotentialSavings, value);
                ShowTotalImpactInPotentialSavingsChanged?.Invoke();
            }
        }

        public static bool ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations
        {
            get
            {
                return EditorPrefs.GetBool(k_ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocationsKey, false);
            }
            set
            {
                if (value == ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations)
                    return;
                EditorPrefs.SetBool(k_ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocationsKey, value);
                FeatureFlags.ManagedCrawlerConsidersPotentialPointersToNativeAllocationsOutsideOfEntitiesNamespace = value;
            }
        }

        public static void ResetMemorySnapshotStoragePathToDefault()
        {
            EditorPrefs.SetString(k_SnapshotPathEditorPerf, k_DefaultPath);
        }

        public static void ResetAllOptOutModalDialogSettings()
        {
            EditorUtilityCompatibilityHelper.SetDialogOptOutDecision(EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisMachine, HeapWarningWindowOptOutKey, false);
            EditorUtilityCompatibilityHelper.SetDialogOptOutDecision(EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisSession, CaptureEditorAfterTargetResetOptOutKey, false);
        }

        public static void OptOutOfAllModalDialogs()
        {
            EditorUtilityCompatibilityHelper.SetDialogOptOutDecision(EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisMachine, HeapWarningWindowOptOutKey, true);
            EditorUtilityCompatibilityHelper.SetDialogOptOutDecision(EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisSession, CaptureEditorAfterTargetResetOptOutKey, true);
        }

        public static void ToggleTruncateTypes()
        {
            EditorPrefs.SetBool(k_TruncateTypes, !MemorySnapshotTruncateTypes);
            TruncateStateChanged?.Invoke();
        }

        public static CaptureFlags MemoryProfilerCaptureFlags
        {
            get
            {
                return (CaptureFlags)EditorPrefs.GetInt(k_SnapshotCaptureFlagsKey, (int)(CaptureFlags.ManagedObjects | CaptureFlags.NativeObjects | CaptureFlags.NativeAllocations | CaptureFlags.NativeAllocationSites | CaptureFlags.NativeStackTraces));
            }
            set
            {
                EditorPrefs.SetInt(k_SnapshotCaptureFlagsKey, (int)value);
            }
        }

        public static bool CaptureWithScreenshot
        {
            get
            {
                return EditorPrefs.GetBool(k_SnapshotCaptureCaptureWithScreenshot, true);
            }
            set
            {
                EditorPrefs.SetBool(k_SnapshotCaptureCaptureWithScreenshot, value);
            }
        }

        public static bool GCCollectWhenCapturingEditor
        {
            get
            {
                return EditorPrefs.GetBool(k_SnapshotGCCollectWhenCapturingEditor, true);
            }
            set
            {
                EditorPrefs.SetBool(k_SnapshotGCCollectWhenCapturingEditor, value);
            }
        }

        public static bool CloseSnapshotsWhenCapturingEditor
        {
            get
            {
                return EditorPrefs.GetBool(k_CloseSnapshotsWhenCapturingEditor, true);
            }
            set
            {
                EditorPrefs.SetBool(k_CloseSnapshotsWhenCapturingEditor, value);
            }
        }

        public static bool ObjectDetailsReferenceSectionVisible
        {
            get
            {
                return EditorPrefs.GetBool(k_ObjectDetailsReferenceSectionVisibleKey, true);
            }
            set
            {
                EditorPrefs.SetBool(k_ObjectDetailsReferenceSectionVisibleKey, value);
            }
        }

        public static float ObjectDetailsReferenceSectionSize
        {
            get
            {
                return EditorPrefs.GetFloat(k_ObjectDetailsReferenceSectionSizeKey, float.NaN);
            }
            set
            {
                EditorPrefs.SetFloat(k_ObjectDetailsReferenceSectionSizeKey, value);
            }
        }

        public static event Action<string[]> AllocationRootsToSplitChanged = delegate { };

        /// <summary>
        /// The allocation rootes listed as "<AreaName>:<ObjectName>" that should get all allocations underneath them listed separately.
        /// if all objects in an area should be split up, only provide the AreaName, or ""<AreaName>:"
        /// </summary>
        public static string[] AllocationRootsToSplit
        {
            get
            {
                var joinedString = SessionState.GetString(k_AllocationRootsToSplitKey, string.Empty);

                if (string.IsNullOrEmpty(joinedString))
                    return Array.Empty<string>();

                return joinedString.Split(';');
            }
            set
            {
                var joinedString = string.Join(";", value);
                SessionState.SetString(k_AllocationRootsToSplitKey, joinedString);
                AllocationRootsToSplitChanged?.Invoke(value);
            }
        }

        /// <summary>
        /// The allocation rootes listed as "<AreaName>:<ObjectName>" that should always get all allocations underneath them listed separately.
        /// if all objects in an area should be split up, only provide the AreaName, or "<AreaName>:"
        /// </summary>
        public static readonly string[] AlwaysSplitRootAllocations = { "UnsafeUtility:" };


        public static QuickSearchUtility.AssetSearchSetting AssetSearchSetting
        {
            get
            {
                return (QuickSearchUtility.AssetSearchSetting)EditorPrefs.GetInt(k_DefaultCopyOptionKey,
                    (int)QuickSearchUtility.AssetSearchSetting.UseAssetsOrFallbackOnAdb);
            }
            set
            {
                var oldValue = AssetSearchSetting;
                if (value == oldValue)
                    return;
                EditorPrefs.SetInt(k_DefaultCopyOptionKey, (int)value);

                // Reinitialze if needed.
                if (EditorWindow.HasOpenInstances<MemoryProfilerWindow>()
                    && QuickSearchUtility.AssetSearchSettingRequiresInitialization(value))
                    QuickSearchUtility.InitializeQuickSearch(forceReinitialization: true);
            }
        }
    }
}
