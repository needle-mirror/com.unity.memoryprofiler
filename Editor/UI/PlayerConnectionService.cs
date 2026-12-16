using System;
using System.Collections;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.EditorCoroutines.Editor;
using Unity.MemoryProfiler.Editor.UI;
using Unity.MemoryProfiler.Editor.UIContentData;
using Unity.Profiling;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.Networking.PlayerConnection;
using UnityEngine;
using UnityEngine.Networking.PlayerConnection;
using UnityEngine.Profiling;
using QueryMemoryProfiler = Unity.Profiling.Memory.MemoryProfiler;

namespace Unity.MemoryProfiler.Editor
{
    internal class PlayerConnectionService : IDisposable
    {
        EditorWindow m_Window;

        IConnectionState m_PlayerConnectionState;
        ISnapshotDataService m_SnapshotDataService;
        string m_ConnectionName;
        string m_ConnectionDisplayName;

        // Capture state
        bool m_CaptureInProgress;
        bool m_SnapshotInProgress;
        bool m_ScreenshotInProgress;
        double m_TimestamprOfLastSnapshotReceived;
        const double k_TimeOutForScreenshots = 60;

        readonly CaptureTargetResetTracker m_TargetResetTracker = new CaptureTargetResetTracker();

        public PlayerConnectionService(EditorWindow window, ISnapshotDataService snapshotDataService)
        {
            m_Window = window;

            m_PlayerConnectionState = PlayerConnectionGUIUtility.GetConnectionState(m_Window);
            m_SnapshotDataService = snapshotDataService;

            CompilationPipeline.compilationStarted += StartedCompilationCallback;
            CompilationPipeline.compilationFinished += FinishedCompilationCallback;

            EditorCoroutineUtility.StartCoroutine(PollTargetConnectionName(), m_Window);
        }

        public event Action PlayerConnectionChanged = delegate { };

        public string PlayerConnectionName => m_ConnectionDisplayName;
        public bool IsConnectedToEditor => m_PlayerConnectionState?.connectedToTarget == ConnectionTarget.Editor;
        internal bool IsCaptureInProgress => m_CaptureInProgress;
        ConnectionTarget CurrentTarget => m_PlayerConnectionState?.connectedToTarget ?? default;

        public void ShowPlayerConnectionSelection(Rect rect)
        {
            PlayerConnectionCompatibilityHelper.ShowTargetSelectionDropdownMenu(m_PlayerConnectionState, rect);
        }

        public void TakeCapture()
        {
            if (EditorApplication.isCompiling)
            {
                Debug.LogError("Unable to snapshot while compilation is ongoing");
                return;
            }

            if (m_CaptureInProgress)
            {
                Debug.LogWarning("Snapshot already in progress.");
                return;
            }

            if (!ConfirmCaptureAfterTargetReset())
            {
                GUIUtility.ExitGUI();
                return;
            }

            if (Application.isBatchMode || EditorUtilityCompatibilityHelper.DisplayDecisionDialogWithOptOut(TextContent.HeapWarningWindowTitle,
                TextContent.HeapWarningWindowContent, TextContent.HeapWarningWindowOK, TextContent.HeapWarningWindowCancel,
                EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisMachine, MemoryProfilerSettings.HeapWarningWindowOptOutKey))
            {
                m_CaptureInProgress = true;
                EditorCoroutineUtility.StartCoroutine(DelayedSnapshotRoutine(), m_Window);
            }
            GUIUtility.ExitGUI();
        }

        bool ConfirmCaptureAfterTargetReset()
        {
            if (!m_TargetResetTracker.ShouldConfirmCapture(CurrentTarget))
                return true;

            return Application.isBatchMode || EditorUtilityCompatibilityHelper.DisplayDecisionDialogWithOptOut(
                TextContent.CaptureEditorAfterTargetResetTitle, TextContent.CaptureEditorAfterTargetResetMessage,
                TextContent.CaptureEditorAfterTargetResetOK, TextContent.CaptureEditorAfterTargetResetCancel,
                EditorUtilityCompatibilityHelper.DialogOptOutDecisionType.ForThisSession, MemoryProfilerSettings.CaptureEditorAfterTargetResetOptOutKey);
        }

        void StartedCompilationCallback(object msg)
        {
            //Disable the capture button during compilation.
            //m_CaptureButtonWithDropdown.SetEnabled(false);
        }

        void FinishedCompilationCallback(object msg)
        {
            //m_CaptureButtonWithDropdown.SetEnabled(true);
        }

        IEnumerator PollTargetConnectionName()
        {
            while (m_Window && m_PlayerConnectionState != null)
            {
                if (PlayerConnectionCompatibilityHelper.Initialized && m_ConnectionName != m_PlayerConnectionState.connectionName)
                {
                    m_ConnectionDisplayName = PlayerConnectionCompatibilityHelper.GetPlayerDisplayName(m_PlayerConnectionState.connectionName);
                    m_ConnectionName = m_PlayerConnectionState.connectionName;
                    PlayerConnectionChanged.Invoke();
                }

                yield return null;
            }
        }

        internal IEnumerator DelayedSnapshotRoutine()
        {
            if (m_SnapshotInProgress || m_ScreenshotInProgress)
            {
                if (m_SnapshotInProgress)
                    Debug.LogWarning("Snapshot already in progress.");

                if (m_ScreenshotInProgress)
                    Debug.LogWarning("Screenshot already in progress.");

                m_CaptureInProgress = false;
                yield break;
            }

            try
            {
                ProgressBarDisplay.ShowBar("Memory capture");
                yield return null; //skip one frame so we can draw the progress bar

                m_SnapshotInProgress = true;
                m_ScreenshotInProgress = true;

                using var capturedSnapshotEvent = MemoryProfilerAnalytics.BeginCapturedSnapshotEvent();

                m_TargetResetTracker.OnCaptureStarted(CurrentTarget);

                if (m_PlayerConnectionState.connectedToTarget == ConnectionTarget.Editor)
                {
                    if (MemoryProfilerSettings.CloseSnapshotsWhenCapturingEditor)
                    {
                        ProgressBarDisplay.UpdateProgress(0.0f, "Closing snapshot...");
                        m_SnapshotDataService.UnloadAll();
                        // Skip a frame
                        yield return null;
                    }

                    if (MemoryProfilerSettings.GCCollectWhenCapturingEditor)
                    {
                        ProgressBarDisplay.UpdateProgress(0.1f, "Collecting garbage...");

                        var oldGCReserved = Profiler.GetMonoHeapSizeLong();
                        // Repeat 6 times together with finalizers wait to give a higher chance to boehm to catch up with pending finalizers.
                        // Finalizers delay collection of objects and may cause other object being considered as referenced.
                        for (var i = 0; i < 6; ++i)
                        {
                            GC.Collect();
                            // Ensure finalizers are executed so we can collect objects with pending finalizers next iteration
                            GC.WaitForPendingFinalizers();
                            // Early exit if we were able to collect successfully and release free heap sections.
                            if (Profiler.GetMonoHeapSizeLong() < oldGCReserved)
                                break;
                        }
                    }
                }

                ProgressBarDisplay.UpdateProgress(0.2f, "Taking capture...");

                var snapshotFolderPath = m_SnapshotDataService.GetSnapshotFolderPath();
                string basePath = Path.Combine(snapshotFolderPath, FileExtensionContent.SnapshotTempFileName);

                bool snapshotCaptureResult = false;
                bool screenshotCaptureResult = false;
                string capturePath = "";

                Action<string, bool, DebugScreenCapture> screenshotCaptureFunc = null;
                if (MemoryProfilerSettings.CaptureWithScreenshot)
                {
                    screenshotCaptureFunc = (string path, bool result, DebugScreenCapture screenCapture) =>
                    {
                        var wasStillWaitingForScreenshot = m_ScreenshotInProgress; // or did it time out?
                        m_ScreenshotInProgress = false;
                        screenshotCaptureResult = result;
                        if (!screenshotCaptureResult)
                            return;

                        if (screenCapture.RawImageDataReference.Length == 0)
                            return;

                        if (wasStillWaitingForScreenshot) // only update progress if not timed out
                            ProgressBarDisplay.UpdateProgress(0.8f, "Processing Screenshot");

                        if (Path.HasExtension(path))
                        {
                            path = Path.ChangeExtension(path, FileExtensionContent.SnapshotTempScreenshotFileExtension);
                        }

                        Texture2D tex = new Texture2D(screenCapture.Width, screenCapture.Height, screenCapture.ImageFormat, false);
                        CopyDataToTexture(tex, screenCapture.RawImageDataReference);
                        File.WriteAllBytes(path, tex.EncodeToPNG());
                        if (Application.isPlaying)
                            UnityEngine.Object.Destroy(tex);
                        else
                            UnityEngine.Object.DestroyImmediate(tex);
                    };
                }

                Action<string, bool> snapshotCaptureFunc = (string path, bool result) =>
                {
                    m_SnapshotInProgress = false;
                    m_TimestamprOfLastSnapshotReceived = EditorApplication.timeSinceStartup;

                    snapshotCaptureResult = result;

                    capturePath = path;
                };

                try
                {
                    if (MemoryProfilerSettings.CaptureWithScreenshot && (m_PlayerConnectionState.connectedToTarget == ConnectionTarget.Player || Application.isPlaying))
                    {
                        QueryMemoryProfiler.TakeSnapshot(basePath, snapshotCaptureFunc, screenshotCaptureFunc, MemoryProfilerSettings.MemoryProfilerCaptureFlags);
                    }
                    else
                    {
                        QueryMemoryProfiler.TakeSnapshot(basePath, snapshotCaptureFunc, MemoryProfilerSettings.MemoryProfilerCaptureFlags);
                        m_ScreenshotInProgress = false; //screenshot is not in progress
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Failed to take a Memory Snapshot. Configured storage path was: {basePath}");
                    throw ex;
                }

                capturedSnapshotEvent.SetResult(snapshotCaptureResult);
                ProgressBarDisplay.UpdateProgress(0.7f);

                // Wait for snapshotting operation to finish and skip one frame to update loading bar
                int skipFrames = 2;
                while (skipFrames > 0)
                {
                    if (!m_SnapshotInProgress)
                        --skipFrames;

                    yield return null;
                }

                // Wait for screenshot op to complete and time out if it does not
                while (m_ScreenshotInProgress)
                {
                    if (EditorApplication.timeSinceStartup - m_TimestamprOfLastSnapshotReceived >= k_TimeOutForScreenshots)
                    {
                        m_ScreenshotInProgress = false;
                        break;
                    }
                    yield return null;
                }

                if (snapshotCaptureResult)
                {
                    ProgressBarDisplay.UpdateProgress(0.9f, "Copying capture...");

                    // Read meta information to build human readable file name
                    var modelBuilder = new SnapshotFileModelBuilder(capturePath);
                    var snapshotFileModel = modelBuilder.Build();
                    if (snapshotFileModel == null)
                    {
                        Debug.LogError($"Failed to read Memory Snapshot at: {capturePath}");
                    }
                    else
                    {
                        FileInfo file = new FileInfo(capturePath);
                        var dateString = snapshotFileModel.Timestamp.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);

                        // Santise the product name
                        var invalidChars = Path.GetInvalidFileNameChars();
                        var prodNameSanitised = new StringBuilder(snapshotFileModel.ProductName);
                        foreach (var t in invalidChars)
                            prodNameSanitised.Replace(t, '_');

                        var finalFileName = $"{prodNameSanitised}_{dateString}{FileExtensionContent.SnapshotFileExtension}";

                        // Move file to the final location
                        var snapshotPath = Path.Combine(snapshotFolderPath, finalFileName);
                        try
                        {
                            File.Move(capturePath, snapshotPath);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogError($"Failed to store Memory Snapshot. Attempted to store as: {snapshotPath}");
                            throw ex;
                        }
                        if (screenshotCaptureResult)
                        {
                            capturePath = Path.ChangeExtension(capturePath, FileExtensionContent.SnapshotTempScreenshotFileExtension);
                            string screenshotPath = Path.ChangeExtension(snapshotPath, FileExtensionContent.SnapshotScreenshotFileExtension);
                            File.Move(capturePath, screenshotPath);
                        }
                    }
                }

                m_SnapshotDataService.SetSnapshotsFolderDirty();
            }
            finally
            {
                ProgressBarDisplay.ClearBar();
                m_SnapshotInProgress = false;
                m_ScreenshotInProgress = false;
                m_CaptureInProgress = false;
            }
        }

        void CopyDataToTexture(Texture2D tex, NativeArray<byte> byteArray)
        {
            unsafe
            {
                var srcPtr = NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(byteArray);
                var dstPtr = tex.GetRawTextureData<byte>().GetUnsafeReadOnlyPtr();
                UnsafeUtility.MemCpy(dstPtr, srcPtr, byteArray.Length * sizeof(byte));
            }
        }

        public void Dispose()
        {
            CompilationPipeline.compilationStarted -= StartedCompilationCallback;
            CompilationPipeline.compilationFinished -= FinishedCompilationCallback;

            m_PlayerConnectionState?.Dispose();
            m_PlayerConnectionState = null;
        }
    }
}
