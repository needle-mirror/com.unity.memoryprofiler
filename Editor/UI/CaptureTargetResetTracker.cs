using UnityEditor;
using UnityEngine.Networking.PlayerConnection;

namespace Unity.MemoryProfiler.Editor
{
    internal class CaptureTargetResetTracker
    {
        // SessionState survives script reloads, which recreate the PlayerConnectionService and with it this tracker.
        const string k_LastCapturedTargetKey = "Unity.MemoryProfiler.Editor.LastCapturedTarget";

        ConnectionTarget LastCapturedTarget
        {
            get => (ConnectionTarget)SessionState.GetInt(k_LastCapturedTargetKey, (int)default(ConnectionTarget));
            set => SessionState.SetInt(k_LastCapturedTargetKey, (int)value);
        }

        public void OnCaptureStarted(ConnectionTarget target)
        {
            LastCapturedTarget = target;
        }

        public bool ShouldConfirmCapture(ConnectionTarget currentTarget)
        {
            return LastCapturedTarget == ConnectionTarget.Player && currentTarget == ConnectionTarget.Editor;
        }

        internal static void ClearPersistedState()
        {
            SessionState.EraseInt(k_LastCapturedTargetKey);
        }
    }
}
