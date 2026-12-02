using System;
using System.Collections.Generic;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using ValheimVRMod.Patches;
using static ValheimVRMod.Utilities.LogUtils;

namespace ValheimVRMod.VRCore.UI
{
    // The keyboard VHVR draws itself on the GUI panel, for a runtime that has none (OpenXR), see
    // VirtualKeyboardBackend. Like the SteamVR keyboard in minimal mode it keeps no text: it only reports keys, and
    // InputManager keeps the text, the caret and the selection.
    //
    // It is made out of plain images rather than buttons, since anything selectable would take the focus off the
    // field being typed into (see PatchKeepFieldFocused).
    class VirtualKeyboard : MonoBehaviour
    {
        // What the keys report, as a terminal would.
        private const string BACKSPACE = "\b";
        private const string ENTER = "\n";
        private const string LEFT = "\u001b[D";
        private const string RIGHT = "\u001b[C";

        // The characters of each row, without and with shift.
        private static readonly string[][] ROWS =
        {
            new[] { "`1234567890-=", "~!@#$%^&*()_+" },
            new[] { "qwertyuiop", "QWERTYUIOP" },
            new[] { "asdfghjkl;'", "ASDFGHJKL:\"" },
            new[] { "zxcvbnm,./", "ZXCVBNM<>?" },
        };
        private const float UNITS_PER_ROW = 15;
        // The text, the character rows and the row of the space bar.
        private const int ROW_COUNT = 6;
        private const float KEY_MARGIN = 0.06f;
        private const int MAX_PREVIEW_LENGTH = 60;

        // In fractions of the GUI panel.
        private static readonly Vector2 PANEL_MIN = new Vector2(0.15f, 0.02f);
        private static readonly Vector2 PANEL_MAX = new Vector2(0.85f, 0.46f);

        private static readonly Color PANEL_COLOR = new Color(0.08f, 0.07f, 0.06f, 1);
        private static readonly Color TEXT_BACKGROUND_COLOR = new Color(0.03f, 0.03f, 0.03f, 1);

        private static VirtualKeyboard instance;

        public static Action<string> OnKey;
        public static Action OnClosed;

        private readonly List<VirtualKeyboardKey> characterKeys = new List<VirtualKeyboardKey>();
        private GameObject panel;
        private VirtualKeyboardKey shiftKey;
        private Text textPreview;
        private Font font;
        private bool isShifted;
        private bool closePending;
        // What cancelling goes back to.
        private string originalText = "";

        public static bool IsShown
        {
            get { return instance != null && instance.panel != null && instance.panel.activeSelf; }
        }

        public static bool Show(string existingText)
        {
            if (instance == null)
            {
                // Apart from the keys, which go with the GUI canvas they are on when the scene changes.
                GameObject gameObject = new GameObject("VHVRVirtualKeyboard");
                DontDestroyOnLoad(gameObject);
                instance = gameObject.AddComponent<VirtualKeyboard>();
            }
            return instance.show(existingText);
        }

        // Closing is reported in the next Update rather than from here, as the SteamVR keyboard also does.
        public static void Hide()
        {
            if (!IsShown)
            {
                return;
            }
            instance.panel.SetActive(false);
            instance.closePending = true;
        }

        private bool show(string existingText)
        {
            if (panel == null)
            {
                Canvas canvas = VRGUI.cursorCanvas;
                if (canvas == null)
                {
                    return false;
                }
                createPanel(canvas);
            }
            originalText = existingText;
            closePending = false;
            setShifted(false);
            panel.SetActive(true);
            // Below the popups and the cursor, which share the canvas.
            panel.transform.SetAsFirstSibling();
            updateTextPreview();
            return true;
        }

        void Update()
        {
            if (closePending)
            {
                closePending = false;
                InputManager.SyncFromField();
                OnClosed?.Invoke();
                return;
            }
            if (!InputManager.keyboardActive)
            {
                return;
            }
            // The keyboard goes along with the dialog it types into, e. g. when the physical keyboard's enter or
            // escape closes that, and the session ends when a scene change takes the keyboard's canvas away.
            if (!IsShown || !isFieldShown())
            {
                InputManager.AbandonSession();
                return;
            }
            updateTextPreview();
        }

        private void updateTextPreview()
        {
            InputManager.SyncFromField();
            string text = InputManager.liveText;
            if (isPassword())
            {
                text = new string('*', text.Length);
            }
            int caret = Mathf.Clamp(InputManager.caret, 0, text.Length);
            text = text.Replace('\n', ' ').Insert(caret, "|");
            // A long text is cut down to the part around the caret.
            int start = Mathf.Clamp(caret - MAX_PREVIEW_LENGTH / 2, 0, Mathf.Max(0, text.Length - MAX_PREVIEW_LENGTH));
            textPreview.text = text.Substring(start, Mathf.Min(MAX_PREVIEW_LENGTH, text.Length - start));
        }

        private static bool isPassword()
        {
            InputField field = InputManager.currentField as InputField;
            TMP_InputField fieldTmp = InputManager.currentField as TMP_InputField;
            return field ? field.inputType == InputField.InputType.Password :
                fieldTmp && fieldTmp.inputType == TMP_InputField.InputType.Password;
        }

        // Whether the field being typed into is still there to be typed into.
        private static bool isFieldShown()
        {
            Component field = InputManager.currentField;
            return field && field.gameObject.activeInHierarchy;
        }

        // Ends the session on the player's request: puts the text back, and closes the dialog it was for.
        private void cancel()
        {
            if (!InputManager.keyboardActive)
            {
                return;
            }
            if (InputManager.chatKeyboardActive)
            {
                InputManager.CancelChat();
                return;
            }
            InputField field = InputManager.currentField as InputField;
            TMP_InputField fieldTmp = InputManager.currentField as TMP_InputField;
            if (field)
            {
                field.text = originalText;
                field.caretPosition = originalText.Length;
            }
            if (fieldTmp)
            {
                fieldTmp.text = originalText;
                fieldTmp.stringPosition = originalText.Length;
            }
            InputManager.AbandonSession();

            if (!fieldTmp)
            {
                return;
            }
            if (TextInput.instance != null && fieldTmp == TextInput.instance.m_inputField)
            {
                TextInput.instance.Hide();
            }
            else if (Minimap.instance != null && fieldTmp == Minimap.instance.m_nameInput)
            {
                // As vanilla does on escape.
                fieldTmp.text = "";
                Minimap.instance.OnPinTextEntered("");
            }
        }

        private void createPanel(Canvas canvas)
        {
            characterKeys.Clear();
            font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");

            panel = createRect("VHVRVirtualKeyboardPanel", canvas.transform, PANEL_MIN, PANEL_MAX);
            panel.SetActive(false);
            // Not faded or made unclickable along with anything else on the canvas.
            panel.AddComponent<CanvasGroup>().ignoreParentGroups = true;
            panel.AddComponent<Image>().color = PANEL_COLOR;
            if (canvas.GetComponent<GraphicRaycaster>() == null)
            {
                LogWarning("The canvas of the virtual keyboard has no raycaster, adding one.");
                canvas.gameObject.AddComponent<GraphicRaycaster>();
            }

            GameObject textBackground = createCell("Text", 0, 0, UNITS_PER_ROW);
            textBackground.AddComponent<Image>().color = TEXT_BACKGROUND_COLOR;
            textPreview = createText(textBackground.transform);

            float x = createCharacterKeys(0, 0);
            createKey("Del", 0, x, 2, BACKSPACE, repeats: true);
            createCharacterKeys(1, 2);
            x = createCharacterKeys(2, 1);
            createKey("Done", 2, x, 3, ENTER, onRelease: true);
            shiftKey = createKey("Shift", 3, 0.5f, 2, null);
            shiftKey.onPressed = delegate { setShifted(!isShifted); };
            createCharacterKeys(3, 2.5f);
            createKey("Cancel", 4, 0.5f, 2, null, onRelease: true).onPressed = cancel;
            createKey("Space", 4, 2.5f, 8, " ");
            createKey("<-", 4, 10.5f, 2, LEFT, repeats: true);
            createKey("->", 4, 12.5f, 2, RIGHT, repeats: true);

            foreach (Transform child in panel.GetComponentsInChildren<Transform>(includeInactive: true))
            {
                child.gameObject.layer = canvas.gameObject.layer;
            }
        }

        // Returns where the next key goes.
        private float createCharacterKeys(int row, float x)
        {
            for (int i = 0; i < ROWS[row][0].Length; i++)
            {
                VirtualKeyboardKey key = createKey("", row, x++, 1, null);
                key.normal = ROWS[row][0][i].ToString();
                key.shifted = ROWS[row][1][i].ToString();
                key.onPressed = delegate { press(isShifted ? key.shifted : key.normal); };
                characterKeys.Add(key);
            }
            return x;
        }

        private VirtualKeyboardKey createKey(
            string label, int row, float x, float width, string output, bool repeats = false, bool onRelease = false)
        {
            // The first row is the text.
            GameObject keyObject = createCell("Key " + label, row + 1, x, width);
            VirtualKeyboardKey key = keyObject.AddComponent<VirtualKeyboardKey>();
            key.image = keyObject.AddComponent<Image>();
            key.label = createText(keyObject.transform);
            key.label.text = label;
            key.repeats = repeats;
            key.actsOnRelease = onRelease;
            key.onPressed = delegate { press(output); };
            key.UpdateColor();
            return key;
        }

        private void press(string output)
        {
            // Shift lasts for one character. Moving the caret or deleting leaves it.
            if (output.Length == 1 && !char.IsControl(output[0]))
            {
                setShifted(false);
            }
            InputManager.SyncFromField();
            OnKey?.Invoke(output);
        }

        private void setShifted(bool shifted)
        {
            isShifted = shifted;
            foreach (VirtualKeyboardKey key in characterKeys)
            {
                key.label.text = shifted ? key.shifted : key.normal;
            }
            shiftKey.isLatched = shifted;
            shiftKey.UpdateColor();
        }

        private GameObject createCell(string name, int row, float x, float width)
        {
            float top = 1 - (float)row / ROW_COUNT;
            return createRect(
                name,
                panel.transform,
                new Vector2((x + KEY_MARGIN) / UNITS_PER_ROW, top - (1 - KEY_MARGIN) / ROW_COUNT),
                new Vector2((x + width - KEY_MARGIN) / UNITS_PER_ROW, top - KEY_MARGIN / ROW_COUNT));
        }

        private static GameObject createRect(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax)
        {
            GameObject gameObject = new GameObject(name, typeof(RectTransform));
            RectTransform rect = gameObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return gameObject;
        }

        private Text createText(Transform parent)
        {
            Text text = createRect("Label", parent, new Vector2(0.02f, 0), new Vector2(0.98f, 1)).AddComponent<Text>();
            text.font = font;
            text.color = Color.white;
            text.alignment = TextAnchor.MiddleCenter;
            text.supportRichText = false;
            text.raycastTarget = false;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 8;
            text.resizeTextMaxSize = 40;
            return text;
        }
    }

    class VirtualKeyboardKey : MonoBehaviour,
        IPointerDownHandler, IPointerUpHandler, IPointerClickHandler, IPointerEnterHandler, IPointerExitHandler
    {
        private const float REPEAT_DELAY = 0.5f;
        private const float REPEAT_INTERVAL = 0.06f;

        private static readonly Color COLOR = new Color(0.22f, 0.19f, 0.16f, 1);
        private static readonly Color HOVERED_COLOR = new Color(0.42f, 0.34f, 0.22f, 1);
        private static readonly Color PRESSED_COLOR = new Color(0.75f, 0.55f, 0.2f, 1);

        public string normal;
        public string shifted;
        public Image image;
        public Text label;
        public Action onPressed;
        public bool repeats;
        // For the keys that close the keyboard: closing it on the press would drop the laser pointer while the
        // trigger is still held, which would then attack or interact with the world.
        public bool actsOnRelease;
        public bool isLatched;

        private bool isHovered;
        private bool isPressed;
        private float nextRepeatTime;

        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left)
            {
                return;
            }
            isPressed = true;
            nextRepeatTime = Time.unscaledTime + REPEAT_DELAY;
            UpdateColor();
            // Rather than on the click, which is lost when the pointer drifts to another key.
            if (!actsOnRelease)
            {
                onPressed();
            }
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (actsOnRelease && eventData.button == PointerEventData.InputButton.Left)
            {
                onPressed();
            }
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            isPressed = false;
            UpdateColor();
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            isHovered = true;
            UpdateColor();
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            isHovered = false;
            UpdateColor();
        }

        void Update()
        {
            // The release is not reported when the laser pointer has left the GUI panel by then.
            if (isPressed && !LaserPointerChords.leftClick)
            {
                isPressed = false;
                UpdateColor();
            }
            if (repeats && isPressed && isHovered && Time.unscaledTime >= nextRepeatTime)
            {
                nextRepeatTime = Time.unscaledTime + REPEAT_INTERVAL;
                onPressed();
            }
        }

        void OnDisable()
        {
            isHovered = isPressed = false;
            UpdateColor();
        }

        public void UpdateColor()
        {
            if (image != null)
            {
                image.color = isPressed || isLatched ? PRESSED_COLOR : isHovered ? HOVERED_COLOR : COLOR;
            }
        }
    }

    // Pressing anything but the selected object deselects that, which would end the editing of the field that the
    // virtual keyboard types into. While it is up, only pressing something else that can be selected does.
    [HarmonyPatch(typeof(PointerInputModule), "DeselectIfSelectionChanged")]
    class PatchKeepFieldFocused
    {
        static bool Prefix(GameObject currentOverGo)
        {
            return !VirtualKeyboard.IsShown || ExecuteEvents.GetEventHandler<ISelectHandler>(currentOverGo) != null;
        }
    }

    // Chatting does not show the cursor in vanilla, and without a cursor there is no laser pointer to type with.
    [HarmonyPatch(typeof(GameCamera), nameof(GameCamera.UpdateMouseCapture))]
    class PatchShowCursorForVirtualKeyboard
    {
        static void Postfix()
        {
            if (VirtualKeyboard.IsShown)
            {
                ZCursor.LockState = CursorLockMode.None;
                ZCursor.Show();
            }
        }
    }
}
