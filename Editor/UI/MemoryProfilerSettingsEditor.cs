using System;
using System.IO;
using System.Runtime.CompilerServices;
using Unity.MemoryProfiler.Editor.UIContentData;
using UnityEditor;
using UnityEngine;
[assembly: InternalsVisibleTo("Unity.MemoryProfiler.Editor.MemoryProfilerModule")]

namespace Unity.MemoryProfiler.Editor
{
    internal class MemoryProfilerSettingsEditor
    {
        public const string SettingsPath = "Preferences/Analysis/Memory Profiler";
        internal class Content
        {
            public static readonly GUIContent SnapshotPathLabel = TextContent.TrTextContent("Memory Snapshot Storage Path");
            public static readonly string OnlyRelativePaths = TextContent.Tr("Only relative paths are allowed");
            public static readonly string OKButton = TextContent.Tr("OK");
            public static readonly string InvalidPathWindow = TextContent.Tr("Invalid Path");
            public static readonly GUIContent MemoryProfilerPackageOverridesMemoryModuleUI = TextContent.TrTextContent("Replace Memory UI in Profiler Window", "If set to true, the Memory Profiler Module UI in the Profiler Window will be replaced with UI from the Memory Profiler package.");
            public static readonly GUIContent ShowReservedMemoryBreakdown = TextContent.TrTextContent("Show reserved native memory breakdown", "If set to true, the Memory Profiler will show reserved native memory broken down to individual allocator in `All Of Memory` view.");
            public static readonly GUIContent ShowAllSystemMemoryView = TextContent.TrTextContent("Show Memory Map view", "If set to true, the Memory Profiler will show additional `Memory Map` view with low-level OS system memory map with breakdown.");
            public static readonly GUIContent SortReferencesWithDifferentRootLast = TextContent.TrTextContent("Sort different-root references last", "If set to true, sorting the References panel by Depth lists rows whose shortest path to root terminates at a different root than the selected item's after all other rows, in either sort direction.");
            public static readonly GUIContent ShowTotalImpactInPotentialSavings = TextContent.TrTextContent("Show total impact in Potential Savings", "If set to true, the `Potential Savings` widget's bar shows the total impact of each category with its exclusive impact marked inside it, and the legend lists the total impact. If set to false, the bar and legend show the exclusive impact only, and the total impact is available from the tooltips.");
            public static readonly GUIContent AssetSearchSettings = TextContent.TrTextContent("Asset Search Provider Settings", "The Memory Profiler uses search features to search for assets listed in the capture within the currently open project. When it finds them, it allows selecting the asset and, if one exists, shows a preview of the asset in the Memory Profiler UI. There have been isolated reports of issues with opening the Memory Profiler based on the indexing of the used search providers. If you are experiencing problems with opening the Memory Profiler Window or extreme delays when selecting assets in it, you could try changing this setting. This setting also affects which providers will be used by the Open in Search button.");

            public static readonly GUIContent TitleSettingsIcon = TextContent.TrIconContent("_Popup", "Settings");
            public static readonly GUIContent HelpIcon = TextContent.TrIconContent("_Help", "Open Documentation");
            public static readonly GUIContent ResetSettings = TextContent.TrTextContent("Revert to default settings");

            public static readonly GUIContent ResetOptOutDialogsButton = TextContent.TrTextContent("Reset Opt-Out settings for dialog prompts", "All dialogs that you have previously opted out of will show up again when they get triggered.");

            public static readonly GUIContent ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations = TextContent.TrTextContent("Parse pointer sized fields as ref. to native", "Normally, only some structs in the Unity.Entities namespace get their pointer sized fields examined as potentially pointing at native allocations when opening a snapshot. Enabling this option could lead to longer capture opening times, and increases the chance of false positives in the references found from managed fields to native allocations. This is only really usefull if you have code that stores pointers in fields that are not pointers or IntPtrs.");
        }
        static class Style
        {
            public static readonly GUIStyle IconButton = new GUIStyle("IconButton");
        }
        const string k_RootPathSignifier = "./";
        const string k_PathOneUpSignifier = "../";

        [SettingsProvider()]
        static SettingsProvider CreateSettingsProvider()
        {
            var provider = new SettingsProvider(SettingsPath, SettingsScope.User)
            {
                guiHandler = searchConext =>
                {
                    PreferencesGUI();
                },

                titleBarGuiHandler = TitleBarGUI,
            };
            provider.PopulateSearchKeywordsFromGUIContentProperties<Content>();
            return provider;
        }

        static void TitleBarGUI()
        {
            GUILayout.FlexibleSpace();
            GUILayout.BeginVertical();
            GUILayout.Space(5);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Content.HelpIcon, Style.IconButton))
                Application.OpenURL(MemoryProfiler.Editor.UIContentData.DocumentationUrls.LatestPackageVersionUrl);
            GUILayout.Space(2);
            if (GUILayout.Button(Content.TitleSettingsIcon, Style.IconButton))
            {
                var menu = new GenericMenu();
                menu.AddItem(Content.ResetSettings, false, () =>
                {
                    MemoryProfilerSettings.ResetMemorySnapshotStoragePathToDefault();
                });
                var position = new Rect(Event.current.mousePosition, Vector2.zero);
                menu.DropDown(position);
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        static bool IsRelativeSnapshotPath(string path) => path.StartsWith(k_RootPathSignifier) || path.StartsWith(k_PathOneUpSignifier);

        // Ends editing and the current GUI pass, so the text field doesn't report the rejected text again after the modal dialog.
        internal static void RejectInvalidSnapshotPath(Func<bool> displayInvalidPathDialog)
        {
            GUIUtility.keyboardControl = 0;
            if (displayInvalidPathDialog())
            {
                // in case this faulty path has actually been saved, fix it back to default
                if (!IsRelativeSnapshotPath(MemoryProfilerSettings.MemorySnapshotStoragePath))
                    MemoryProfilerSettings.ResetMemorySnapshotStoragePathToDefault();
            }
            GUIUtility.ExitGUI();
        }

        static void PreferencesGUI()
        {
            float layoutMaxWidth = 500;
            float s_DefaultLabelWidth = 250;
            float m_LabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = s_DefaultLabelWidth;
            GUILayout.BeginHorizontal(GUILayout.MaxWidth(layoutMaxWidth));
            GUILayout.Space(10);
            GUILayout.BeginVertical();
            GUILayout.Space(10);
            {
                EditorGUI.BeginChangeCheck();
                var val = EditorGUILayout.DelayedTextField(Content.SnapshotPathLabel, MemoryProfilerSettings.MemorySnapshotStoragePath);

                if (EditorGUI.EndChangeCheck())
                {
                    if (!IsRelativeSnapshotPath(val))
                    {
                        RejectInvalidSnapshotPath(() => EditorUtilityCompatibilityHelper.DisplayDecisionDialog(Content.InvalidPathWindow, Content.OnlyRelativePaths, Content.OKButton));
                    }
                    else
                    {
                        MemoryProfilerSettings.MemorySnapshotStoragePath = val;
                        var collectionPath = MemoryProfilerSettings.AbsoluteMemorySnapshotStoragePath;
                        var info = new DirectoryInfo(collectionPath);
                        if (!info.Exists)
                        {
                            info = Directory.CreateDirectory(collectionPath);
                            if (!info.Exists)
                                throw new UnityException("Failed to create directory, with provided preferences path: " + collectionPath);
                        }
                    }
                }
                MemoryProfilerSettings.MemoryProfilerPackageOverridesMemoryModuleUI = EditorGUILayout.Toggle(Content.MemoryProfilerPackageOverridesMemoryModuleUI, MemoryProfilerSettings.MemoryProfilerPackageOverridesMemoryModuleUI);
                if (GUILayout.Button(Content.ResetOptOutDialogsButton))
                {
                    MemoryProfilerSettings.ResetAllOptOutModalDialogSettings();
                }
                var newTruncateValue = EditorGUILayout.Toggle(new GUIContent(TextContent.TruncateTypeName), MemoryProfilerSettings.MemorySnapshotTruncateTypes);
                if (newTruncateValue != MemoryProfilerSettings.MemorySnapshotTruncateTypes)
                {
                    MemoryProfilerSettings.ToggleTruncateTypes();
                }
                MemoryProfilerSettings.ShowReservedMemoryBreakdown = EditorGUILayout.Toggle(Content.ShowReservedMemoryBreakdown, MemoryProfilerSettings.ShowReservedMemoryBreakdown);
                MemoryProfilerSettings.ShowMemoryMapView = EditorGUILayout.Toggle(Content.ShowAllSystemMemoryView, MemoryProfilerSettings.ShowMemoryMapView);
                MemoryProfilerSettings.SortReferencesWithDifferentRootLast = EditorGUILayout.Toggle(Content.SortReferencesWithDifferentRootLast, MemoryProfilerSettings.SortReferencesWithDifferentRootLast);
                MemoryProfilerSettings.ShowTotalImpactInPotentialSavings = EditorGUILayout.Toggle(Content.ShowTotalImpactInPotentialSavings, MemoryProfilerSettings.ShowTotalImpactInPotentialSavings);
                MemoryProfilerSettings.ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations = EditorGUILayout.Toggle(Content.ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations, MemoryProfilerSettings.ConsiderAllPointerSizedFieldsAsPotentialPointersAtNativeAllocations);

                if (MemoryProfilerSettings.InternalMode)
                    MemoryProfilerSettings.AssetSearchSetting = (QuickSearchUtility.AssetSearchSetting)EditorGUILayout.EnumPopup(Content.AssetSearchSettings, MemoryProfilerSettings.AssetSearchSetting);
            }
            GUILayout.EndVertical();
            GUILayout.EndHorizontal();
            EditorGUIUtility.labelWidth = m_LabelWidth;
        }
    }
}
