using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace PlayerTools
{
    /* The road tool for the player: turns input into calls of RoadToolSession, and shows the session in the interface and in the world. */
    [RequireComponent(typeof(PanelRenderer))]
    public class RoadToolController : MonoBehaviour
    {
        [Tooltip("Roads the player can build.")]
        [SerializeField] private ZoneLaneProfile[] _profiles = System.Array.Empty<ZoneLaneProfile>();
        [SerializeField] private ZoneConnectOptions _options = ZoneConnectOptions.Default;
        [Tooltip("Empty = the main camera.")]
        [SerializeField] private Camera _camera;
        [Tooltip("Height of the ground on which roads are drawn (m).")]
        [SerializeField] private float _groundHeight;

        [Header("Preview")]
        [SerializeField] private Material _possible;
        [SerializeField] private Material _previewLines;
        [SerializeField] private Material _removal;
        [SerializeField] private float _previewHeight = 0.08f;

        [Header("Input")]
        [SerializeField] private InputAction _point = new InputAction("Point", InputActionType.Value, "<Pointer>/position");
        [SerializeField] private InputAction _place = new InputAction("Place", InputActionType.Button, "<Mouse>/leftButton");
        [SerializeField] private InputAction _bend = new InputAction("Hold to add a bend", InputActionType.Button, "<Keyboard>/shift");
        [SerializeField] private InputAction _nextOption = new InputAction("Next option", InputActionType.Button, "<Mouse>/rightButton");
        [SerializeField] private InputAction _nextStartOption = new InputAction("Next option at the start", InputActionType.Button, "<Keyboard>/q");
        [SerializeField] private InputAction _cancel = new InputAction("Cancel", InputActionType.Button, "<Keyboard>/escape");

        private PanelRenderer _panelRenderer;
        private int _uiVersion = -1;
        private VisualElement _root, _markers, _buildSettings, _startSection, _endSection;
        private Button _buildButton, _removeButton;
        private Label _status, _help;
        private OptionList _startList, _endList;
        private readonly List<Label> _markerPool = new List<Label>();
        private int _usedMarkers;

        private World _world;
        private Mesh _previewMesh;
        private int _profile;
        private bool _connectCrossings = true;

        /* Null while no world is running. */
        public RoadToolSession Session { get; private set; }

        private IEnumerable<InputAction> Actions => new[] { _point, _place, _bend, _nextOption, _nextStartOption, _cancel };

        private void Awake()
        {
            _panelRenderer = GetComponent<PanelRenderer>();
            _panelRenderer.RegisterUIReloadCallback(OnUiReload);
            _previewMesh = new Mesh { name = "Road preview", hideFlags = HideFlags.DontSave };
        }

        private void OnDestroy()
        {
            _panelRenderer.UnregisterUIReloadCallback(OnUiReload);
            Destroy(_previewMesh);
        }

        private void OnEnable()
        {
            foreach (var action in Actions) action.Enable();
        }

        private void OnDisable()
        {
            foreach (var action in Actions) action.Disable();
            Session?.Dispose();
            Session = null;
            _world = null;
        }

        private void Update()
        {
            if (!UpdateWorld()) return;
            bool isOverUi = IsOverUi();
            if (!isOverUi && TryGetGround(out var ground)) Session.Cursor = ground;
            Session.Refresh();
            if (!isOverUi) HandlePointer();
            else if (_place.WasReleasedThisFrame() && Session.Mode == RoadToolMode.Remove) Session.Cancel();
            if (_nextStartOption.WasPressedThisFrame() && Session.HasStart) Session.Start.SelectNext();
            if (_cancel.WasPressedThisFrame()) Session.Cancel();
            ShowPreview();
            ShowUi();
        }

        private bool UpdateWorld()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world != _world || Session == null)
            {
                Session?.Dispose();
                Session = null;
                _world = world;
                if (world == null || !world.IsCreated) return false;
                Session = new RoadToolSession(world, _options) { ConnectCrossings = _connectCrossings };
                SelectProfile(_profile);
            }
            return world != null && world.IsCreated;
        }

        private void SelectProfile(int index)
        {
            if (index < 0 || index >= _profiles.Length || _profiles[index] == null || Session == null) return;
            _profile = index;
            var blob = _profiles[index].CreateBlob();
            Session.SetProfile(blob);
            blob.Dispose();
        }

        #region Input

        private void HandlePointer()
        {
            if (Session.Mode == RoadToolMode.Build)
            {
                if (_nextOption.WasPressedThisFrame()) Session.SelectNext();
                if (!_place.WasPressedThisFrame()) return;
                if (_bend.IsPressed() && Session.HasStart) Session.AddBend(); else Session.PlaceStartOrBuild();
                return;
            }
            if (_place.WasPressedThisFrame()) Session.BeginRemoval();
            if (_place.WasReleasedThisFrame()) Session.EndRemoval();
        }

        private Camera Camera => _camera != null ? _camera : Camera.main;

        private bool TryGetGround(out float3 position)
        {
            position = default;
            var viewer = Camera;
            if (viewer == null) return false;
            var ray = viewer.ScreenPointToRay(_point.ReadValue<Vector2>());
            if (!new Plane(Vector3.up, new Vector3(0f, _groundHeight, 0f)).Raycast(ray, out float distance)) return false;
            position = ray.GetPoint(distance);
            return true;
        }

        private bool IsOverUi()
        {
            if (_root?.panel == null) return false;
            var pointer = _point.ReadValue<Vector2>();
            return _root.panel.Pick(RuntimePanelUtils.ScreenToPanel(_root.panel, new Vector2(pointer.x, Screen.height - pointer.y))) != null;
        }

        #endregion

        #region World

        private void ShowPreview()
        {
            if (!Session.Preview.IsCreated) return;
            bool isBuilding = Session.Mode == RoadToolMode.Build;
            if (isBuilding && !Session.CanBuild) return;
            ZoneGraphMesh.Fill(_previewMesh, ref Session.Preview.Value, Session.HighlightIds, _previewHeight);
            Draw(0, isBuilding ? _possible : _removal);
            Draw(1, _previewLines);
        }

        private void Draw(int subMesh, Material material)
        {
            if (material != null) Graphics.RenderMesh(new RenderParams(material) { worldBounds = _previewMesh.bounds }, _previewMesh, subMesh, Matrix4x4.identity);
        }

        #endregion

        #region Interface

        /* Also called when the document was changed while the game runs. */
        private void OnUiReload(PanelRenderer panelRenderer, VisualElement root, int version)
        {
            if (version == _uiVersion) return;
            _uiVersion = version;
            _root = root;
            _root.pickingMode = PickingMode.Ignore;
            _markers = root.Q("markers");
            _buildSettings = root.Q("build-settings");
            _startSection = root.Q("start-section");
            _endSection = root.Q("end-section");
            _status = root.Q<Label>("status");
            _help = root.Q<Label>("help");
            _markerPool.Clear();
            _startList = new OptionList(root.Q("start-options"), index => Session?.Start.Select(index));
            _endList = new OptionList(root.Q("end-options"), index => Session?.End.Select(index));

            _buildButton = root.Q<Button>("build");
            _removeButton = root.Q<Button>("remove");
            _buildButton.clicked += () => Session?.SetMode(RoadToolMode.Build);
            _removeButton.clicked += () => Session?.SetMode(RoadToolMode.Remove);

            var profile = root.Q<DropdownField>("profile");
            profile.choices = new List<string>();
            foreach (var choice in _profiles) profile.choices.Add(choice == null ? "-" : string.IsNullOrEmpty(choice._name) ? choice.name : choice._name);
            if (_profile < profile.choices.Count) profile.SetValueWithoutNotify(profile.choices[_profile]);
            profile.RegisterValueChangedCallback(_ => SelectProfile(profile.index));

            var crossings = root.Q<Toggle>("crossings");
            crossings.SetValueWithoutNotify(_connectCrossings);
            crossings.RegisterValueChangedCallback(change =>
            {
                _connectCrossings = change.newValue;
                if (Session != null) Session.ConnectCrossings = change.newValue;
            });
        }

        private void ShowUi()
        {
            if (_root == null) return;
            bool isBuilding = Session.Mode == RoadToolMode.Build;
            _buildButton.EnableInClassList("selected", isBuilding);
            _removeButton.EnableInClassList("selected", !isBuilding);
            SetVisible(_buildSettings, isBuilding);
            SetVisible(_startSection, isBuilding && !Session.AddsLane);
            SetVisible(_endSection, isBuilding && Session.HasStart);

            _usedMarkers = 0;
            if (isBuilding)
            {
                _startList.Show(Session.Start);
                _endList.Show(Session.End);
                if (!Session.AddsLane) ShowMarkers(Session.Start, Session.HasStart);
                if (Session.HasStart) ShowMarkers(Session.End, false);
            }
            bool hasProblem = isBuilding && Session.Plan != null && !Session.CanBuild;
            if (hasProblem) AddMarker(Session.Plan.ProblemPosition, "!", "marker-problem");
            for (int i = _usedMarkers; i < _markerPool.Count; i++) SetVisible(_markerPool[i], false);

            _status.EnableInClassList("status-problem", hasProblem);
            SetText(_status, GetStatus());
            SetText(_help, isBuilding
                ? Session.HasStart ? "Click: build. Shift + click: bend. Right click: next option at the end. Q: next option at the start. Esc: cancel." : "Click: start of the road. Right click: next option."
                : "Click: remove a road. Drag along it: remove a part. Esc: cancel.");
        }

        private string GetStatus()
        {
            if (Session.Mode == RoadToolMode.Remove) return !Session.HasRoadToRemove ? "No road here" : Session.RemovesWholeRoad ? "Remove this road" : "Remove this part";
            if (_profiles.Length == 0) return "No lane profiles are set";
            if (!Session.HasStart) return "Choose where the road starts";
            if (!Session.CanBuild) return RoadToolTexts.Describe(Session.Plan?.Problem ?? ZoneRoadProblem.TooShort);
            if (Session.AddsLane) return "Ready to add a lane";
            int crossings = Session.Plan.CrossingCount;
            return crossings == 0 ? "Ready to build" : crossings == 1 ? "Ready to build, with 1 crossing" : $"Ready to build, with {crossings} crossings";
        }

        /* All options where they are. The selected one is larger. */
        private void ShowMarkers(ZoneConnectionChoice choice, bool onlySelected)
        {
            for (int i = 0; i < choice.Options.Count; i++)
            {
                var option = choice.Options[i];
                if (option.Type == ZoneConnectionType.None || (onlySelected && i != choice.Index)) continue;
                AddMarker(option.Position, (i + 1).ToString(), i == choice.Index ? "marker-selected" : null);
            }
        }

        private void AddMarker(float3 position, string text, string look)
        {
            var viewer = Camera;
            if (viewer == null || viewer.WorldToViewportPoint(position).z <= 0f) return;
            if (_usedMarkers == _markerPool.Count)
            {
                var added = new Label { pickingMode = PickingMode.Ignore };
                added.AddToClassList("marker");
                _markers.Add(added);
                _markerPool.Add(added);
            }
            var marker = _markerPool[_usedMarkers++];
            SetVisible(marker, true);
            SetText(marker, text);
            marker.EnableInClassList("marker-selected", look == "marker-selected");
            marker.EnableInClassList("marker-problem", look == "marker-problem");
            var place = RuntimePanelUtils.CameraTransformWorldToPanel(_root.panel, position, viewer);
            marker.style.left = place.x;
            marker.style.top = place.y;
            if (look != null) marker.BringToFront();
        }

        private static void SetVisible(VisualElement element, bool isVisible) => element.EnableInClassList("hidden", !isVisible);

        private static void SetText(TextElement element, string text)
        {
            if (element.text != text) element.text = text;
        }

        /* One button for each option. */
        private sealed class OptionList
        {
            private readonly VisualElement _parent;
            private readonly System.Action<int> _select;
            private readonly List<Button> _buttons = new List<Button>();

            public OptionList(VisualElement parent, System.Action<int> select)
            {
                _parent = parent;
                _select = select;
            }

            public void Show(ZoneConnectionChoice choice)
            {
                while (_buttons.Count < choice.Options.Count)
                {
                    int index = _buttons.Count;
                    var button = new Button(() => _select(index)) { focusable = false };
                    button.AddToClassList("option");
                    _parent.Add(button);
                    _buttons.Add(button);
                }
                for (int i = 0; i < _buttons.Count; i++)
                {
                    bool isUsed = i < choice.Options.Count;
                    SetVisible(_buttons[i], isUsed);
                    if (!isUsed) continue;
                    var option = choice.Options[i];
                    string name = RoadToolTexts.Describe(option.Type);
                    bool isBlocked = option.Problem != ZoneRoadProblem.None;
                    SetText(_buttons[i], isBlocked ? $"{i + 1}  {name}: {RoadToolTexts.Describe(option.Problem)}" : $"{i + 1}  {name}");
                    _buttons[i].EnableInClassList("selected", i == choice.Index);
                    _buttons[i].EnableInClassList("blocked", isBlocked);
                }
            }
        }

        #endregion
    }

    public static class RoadToolTexts
    {
        public static string Describe(ZoneConnectionType type) => type switch
        {
            ZoneConnectionType.Continue => "Continue this road",
            ZoneConnectionType.Opening => "Use the free opening",
            ZoneConnectionType.RoadEnd => "Junction at the road end",
            ZoneConnectionType.RoadMiddle => "Junction along the road",
            ZoneConnectionType.Junction => "Join the junction",
            ZoneConnectionType.AddLane => "Add a lane to this road",
            _ => "Leave unconnected",
        };

        public static string Describe(ZoneRoadProblem problem) => problem switch
        {
            ZoneRoadProblem.TooShort => "The road is too short",
            ZoneRoadProblem.OtherTooShort => "No room for a junction on the other road",
            ZoneRoadProblem.AngleTooSmall => "The roads are too close to each other",
            ZoneRoadProblem.TurnTooSharp => "The turn is too sharp",
            ZoneRoadProblem.CrossingsTooClose => "Two junctions are too close to each other",
            ZoneRoadProblem.ThroughJunction => "The road runs through a junction",
            ZoneRoadProblem.LanesDoNotFit => "The lanes do not fit together",
            ZoneRoadProblem.Overlap => "Roads would lie on each other here",
            ZoneRoadProblem.SameConnection => "Both ends would be connected at the same place",
            ZoneRoadProblem.Gone => "The road to connect to has changed",
            _ => "",
        };
    }
}
