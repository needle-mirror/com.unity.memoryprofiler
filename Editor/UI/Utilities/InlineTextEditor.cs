using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace Unity.MemoryProfiler.Editor.UI
{
    /// <summary>
    /// In-place editing of a label via a <see cref="TextField"/> that takes its place, commits on Enter or on
    /// losing focus, and discards on Escape.
    /// </summary>
    /// <remarks>
    /// The ways this goes wrong are subtle enough to be worth having in exactly one place:
    /// <list type="bullet">
    /// <item>The field is delayed, so the text on screen is an edit buffer separate from the field's value.
    /// Restoring the value does not restore the text, and the commit path reads the text, so a cancel has to
    /// suppress the commit rather than rely on putting the old value back.</item>
    /// <item>Hiding the field blurs it, which raises <see cref="FocusOutEvent"/>, which is a commit signal. Every
    /// close therefore passes back through the commit path whether or not that was intended, which is what
    /// <c>m_Closing</c> exists to stop.</item>
    /// <item>A delayed <see cref="TextField"/> keeps focus when Enter is pressed, so Enter must commit explicitly or
    /// nothing happens until focus is lost some other way.</item>
    /// <item>Only the field and its visual input are focusable; the inner <see cref="TextElement"/> is not, and
    /// <see cref="Focusable.Focus"/> on a non-focusable element clears focus instead of granting it. Focus
    /// therefore has to target the field and let <c>delegatesFocus</c> route it inwards.</item>
    /// <item>One key press arrives as two events, a key code and then a character. A menu item activated from the
    /// keyboard gives the field focus between the two, so the character half lands in the edit field and reads as
    /// Enter, committing it immediately. Hence <c>m_UserHasTyped</c>.</item>
    /// </list>
    /// </remarks>
    internal sealed class InlineTextEditor
    {
        /// <summary>Focus can take several panel updates to arrive; give up rather than retry forever if it never does.</summary>
        const int k_MaxFocusAttempts = 60;

        readonly TextField m_Field;
        readonly VisualElement m_Display;
        readonly TextElement m_InputArea;

        readonly Func<string> m_ReadValue;
        readonly Action<string> m_Commit;
        readonly Func<string, string> m_Sanitize;
        readonly Func<string, bool> m_Validate;
        readonly Action m_Closed;

        /// <summary>
        /// True from construction until <see cref="Open"/>, and again from each close until the next open.
        /// Closing hides the field, which blurs it, and that blur is a commit signal, so without this every close
        /// would commit, including a cancel. The blur is not always dispatched in the same frame as the hide, so
        /// this cannot be scoped to the call itself.
        /// </summary>
        bool m_Closing = true;

        int m_FocusAttempts;

        /// <summary>
        /// False from <see cref="Open"/> until the first key-down carrying a real key code. Gates the
        /// character-only swallow in <c>OnKeyDown</c> and the re-selection in <c>TryTakeFocus</c>.
        /// </summary>
        bool m_UserHasTyped;

        /// <param name="field">The field shown while editing.</param>
        /// <param name="display">The label shown while not editing.</param>
        /// <param name="readValue">The committed value, used to seed the edit field and to restore on cancel.</param>
        /// <param name="commit">Applies the edit.</param>
        /// <param name="sanitize">Optional cleanup applied to the typed text before committing.</param>
        /// <param name="validate">Optional. Returning false rejects the text: Enter is swallowed and
        /// editing continues. Also called as the user types, so validation feedback can track input.</param>
        /// <param name="closed">Optional. Called after editing ends, however it ended.</param>
        public InlineTextEditor(
            TextField field,
            VisualElement display,
            Func<string> readValue,
            Action<string> commit,
            Func<string, string> sanitize = null,
            Func<string, bool> validate = null,
            Action closed = null)
        {
            m_Field = field;
            m_Display = display;
            m_InputArea = field?.Q<TextElement>();
            m_ReadValue = readValue;
            m_Commit = commit;
            m_Sanitize = sanitize;
            m_Validate = validate;
            m_Closed = closed;

            if (m_Field == null)
                return;

            m_Field.isDelayed = true;
            m_Field.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            m_Field.RegisterCallback<KeyUpEvent>(OnKeyUp);
            m_Field.RegisterCallback<MouseUpEvent>(OnMouseUp);
            m_Field.RegisterCallback<FocusOutEvent>(OnFocusOut);
        }

        /// <summary>True while the edit field is shown.</summary>
        public bool IsOpen => m_Field is { visible: true };

        /// <summary>Swaps the label for the edit field, seeds it with the committed value and takes focus.</summary>
        public void Open()
        {
            if (m_Field == null)
                return;

            m_Closing = false;
            m_UserHasTyped = false;

            UIElementsHelper.SwitchVisibility(m_Field, m_Display);
            m_Field.SetValueWithoutNotify(m_ReadValue?.Invoke() ?? string.Empty);

            // Select the text so typing replaces it. The field has not necessarily been laid out on
            // its first open, so the selection is retried once it has been. This is defensive: with
            // focus landing correctly the framework's own selectAllOnFocus already covers the normal
            // case, and no confirmed fault requires this retry - it is kept because it is cheap,
            // guarded by IsOpen, and unregistered on close, so it cannot fire late.
#if UNITY_6000_0_OR_NEWER
            m_InputArea?.RegisterCallbackOnce<GeometryChangedEvent>(OnFirstLayout);
#else
            m_InputArea?.RegisterCallback<GeometryChangedEvent>(OnFirstLayout);
#endif

            // Take focus, retrying until it actually lands.
            //
            // The caller has just asked the platform to bring the window forward, and that
            // completes asynchronously - focus has to finish being handed over after a dialog or
            // menu closes. A focus request made before the panel owns focus is dropped, so asking
            // once on the next panel update is a bet: it worked for some invocations and not others,
            // leaving the field open but dead to the keyboard. There is no event for "the window has
            // focus now" to wait on, so check each update instead of assuming. A keystroke arriving
            // is itself proof focus landed, so typing ends the retry too.
            m_FocusAttempts = 0;
            m_Field.schedule.Execute(TryTakeFocus).Until(FocusAttemptsFinished);
        }

        /// <summary>Abandons the edit without applying it.</summary>
        /// <remarks>
        /// Do not call this and then immediately <see cref="Open"/> the same instance: closing schedules a
        /// <see cref="FocusOutEvent"/> that may arrive after <see cref="Open"/> has cleared <c>m_Closing</c>, and
        /// that stale blur then commits the reopened field. A single blur cannot be attributed to a particular
        /// close, so this is prevented at the call site rather than guarded here. Reopening an already-open field
        /// is safe.
        /// </remarks>
        public void Cancel()
        {
            if (!IsOpen)
                return;

            m_Field.SetValueWithoutNotify(m_ReadValue?.Invoke() ?? string.Empty);
            Close();
        }

        /// <summary>
        /// Releases listeners that outlive a single edit. The row's view can be recycled or disposed while a field
        /// is being edited.
        /// </summary>
        public void Detach()
        {
            m_InputArea?.UnregisterCallback<GeometryChangedEvent>(OnFirstLayout);
        }

        void CommitAndClose()
        {
            var text = m_Sanitize != null ? m_Sanitize(m_Field.text) : m_Field.text;
            Close();
            m_Commit?.Invoke(text);
        }

        void Close()
        {
            if (m_Closing)
                return;

            m_Closing = true;
            Detach();
            UIElementsHelper.SwitchVisibility(m_Field, m_Display, false);
            m_Closed?.Invoke();
        }

        void TryTakeFocus()
        {
            if (FocusAttemptsFinished())
                return;

            m_FocusAttempts++;

            // Focus the field rather than its inner TextElement: only the field and its visual
            // input are given focusable = true by BaseField, and Focusable.Focus() on a
            // non-focusable element takes the canGrabFocus == false branch and calls
            // SwitchFocus(null) - clearing focus rather than doing nothing. Going through the field
            // lets delegatesFocus route inwards, so the caret appears and typing works.
#if UNITY_6000_0_OR_NEWER
            m_Field.Focus();
#else
            // 2022.3 has no delegatesFocus, so the field only becomes the focused element; typing needs its input focused.
            (m_Field.Q(TextField.textInputUssName) ?? m_Field).Focus();
#endif

            // Re-selecting after the user has typed loses their input on the next keystroke.
            if (!m_UserHasTyped)
                m_Field.SelectAll();
        }

        /// <summary>Side-effect free: used both as the scheduler's stop condition and as an early-out inside the attempt itself.</summary>
        bool FocusAttemptsFinished()
        {
            return !IsOpen || m_UserHasTyped || HasKeyboardFocus() || m_FocusAttempts >= k_MaxFocusAttempts;
        }

        bool HasKeyboardFocus()
        {
            return m_Field.focusController?.focusedElement is VisualElement focused
                && (focused == m_Field || m_Field.Contains(focused));
        }

        void OnFirstLayout(GeometryChangedEvent _)
        {
#if !UNITY_6000_0_OR_NEWER
            m_InputArea?.UnregisterCallback<GeometryChangedEvent>(OnFirstLayout);
#endif
            if (IsOpen && !m_UserHasTyped)
                m_Field.SelectAll();
        }

        void OnKeyDown(KeyDownEvent evt)
        {
            if (!m_UserHasTyped)
            {
                if (evt.keyCode == KeyCode.None)
                {
                    // The OS sends the physical key as a key code and then, separately, whatever
                    // character that press produces. A menu item activated from the keyboard means
                    // the field takes focus between the two, so the character half lands here - and
                    // IsEnterOrSimilar matches on character alone, so it would commit the rename the
                    // instant it opened. It would also replace the freshly selected text.
                    //
                    // Eat character-only key-downs until a real key code arrives, i.e. until the
                    // user actually types something. Typing any character sends its key code first,
                    // so this closes on the user's first real keystroke.
                    evt.StopPropagation();
                    return;
                }

                m_UserHasTyped = true;
            }

            if (IsEnterOrSimilar(evt))
            {
                if (m_Validate != null && !m_Validate(m_Field.text))
                {
                    // Keep editing rather than letting the field finish with an invalid value.
                    evt.StopImmediatePropagation();
#if UNITY_6000_0_OR_NEWER
                    m_Field.focusController?.IgnoreEvent(evt);
#else
                    evt.PreventDefault();
#endif
                    return;
                }

                CommitAndClose();
                evt.StopPropagation();
            }
            else if (evt.keyCode == KeyCode.Escape)
            {
                Cancel();
                evt.StopImmediatePropagation();
            }
        }

        void OnKeyUp(KeyUpEvent _)
        {
            // Validated on key up rather than key down: on key down the field's text does not yet
            // include the key just pressed.
            m_Validate?.Invoke(m_Field.text);
        }

        void OnMouseUp(MouseUpEvent evt)
        {
            // A click inside the field must not reach the row, which would open the snapshot.
            evt.StopImmediatePropagation();
        }

        void OnFocusOut(FocusOutEvent evt)
        {
            if (m_Closing)
                return;

#if !UNITY_6000_0_OR_NEWER
            // On 2022.3, focusing the field raises a blur whose target is the field or its inner input.
            if (evt.relatedTarget is VisualElement gainingFocus && (gainingFocus == m_Field || m_Field.Contains(gainingFocus)))
                return;
#endif

            // Deliberately not validated: rejecting here can leave the user with an invalid value
            // and no focus, which is awkward to recover from.
            CommitAndClose();
        }

        static bool IsEnterOrSimilar(KeyDownEvent evt)
        {
            return evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter ||
                evt.character == '\n' || evt.character == '\r' || evt.character == 0x10;
        }
    }
}
