// How far a ship has gone this turn, measured from the centre of its pieces, against its speed.
//
// Like the line a mini draws when moved: a line on the board from where the ship's centre was at the start of the
// turn to where it is now, with the distance on it. Distances are in the campaign's first distance unit (TaleSpire's
// own: CampaignSessionManager.DistanceUnits[0], e.g. 5 ft a tile). "Moved" is the straight line from the turn's start;
// "path" adds up every step, for a ship that has gone round something. Drawn for the GM only (a local line).

using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace SlabMover
{
    public class TurnTracker
    {
        private class Track
        {
            public float3 Start, Last;
            public float Path;
        }

        private readonly Dictionary<string, Track> _tracks = new Dictionary<string, Track>();
        private GameObject _line;
        private LineRenderer _renderer;
        private TextMesh _label;

        public static (string name, float perTile) Unit()
        {
            var units = CampaignSessionManager.DistanceUnits;
            if (units != null && units.Length > 0 && units[0].NumberPerTile > 0) return (units[0].Name, units[0].NumberPerTile);
            return ("ft", 5f);
        }

        /// <summary>The ship's centre now (its pieces' box centre, at its keel); call when it is not mid-move.</summary>
        public void Observe(string ship, float3 centre)
        {
            if (!_tracks.TryGetValue(ship, out var t))
            {
                _tracks[ship] = new Track { Start = centre, Last = centre };
                return;
            }
            float step = math.distance(centre, t.Last);
            if (step < 0.05f) return;
            t.Path += step;
            t.Last = centre;
        }

        public void NewTurn(string ship) => _tracks.Remove(ship);

        public void Rename(string from, string to)
        {
            if (!_tracks.TryGetValue(from, out var t)) return;
            _tracks.Remove(from);
            _tracks[to] = t;
        }

        public void Clear()
        {
            _tracks.Clear();
            Hide();
        }

        /// <summary>Moved (straight from the turn's start) and path, in the campaign's unit; zeros if not tracked.</summary>
        public (float moved, float path) Distances(string ship)
        {
            if (ship == null || !_tracks.TryGetValue(ship, out var t)) return (0, 0);
            float per = Unit().perTile;
            return (math.distance(t.Start, t.Last) * per, t.Path * per);
        }

        /// <summary>Draws (or hides) the turn line for the selected ship.</summary>
        public void Draw(string ship, float speed)
        {
            if (ship == null || !_tracks.TryGetValue(ship, out var t) || t.Path < 0.05f)
            {
                Hide();
                return;
            }
            if (_line == null) Build();
            if (_line == null) return;
            _line.SetActive(true);
            // a little above the keels, so the line is not lost inside the ground or the hull's bottom
            Vector3 a = (Vector3)(t.Start + new float3(0, 0.1f, 0)), b = (Vector3)(t.Last + new float3(0, 0.1f, 0));
            _renderer.SetPosition(0, a);
            _renderer.SetPosition(1, b);
            var (moved, path) = Distances(ship);
            var (unit, _) = Unit();
            bool over = speed > 0 && moved > speed + 0.01f;
            Color colour = over ? new Color(0.9f, 0.3f, 0.2f) : new Color(0.95f, 0.7f, 0.25f);
            _renderer.startColor = _renderer.endColor = colour;
            _label.text = speed > 0 ? $"{moved:0.#} / {speed:0.#} {unit}" : $"{moved:0.#} {unit}";
            if (path > moved + 0.5f) _label.text += $"\n(path {path:0.#})";
            _label.color = colour;
            var cam = CameraController.GetCamera();
            _label.transform.position = (a + b) * 0.5f + Vector3.up * 0.6f;
            if (cam != null) _label.transform.rotation = Quaternion.LookRotation(_label.transform.position - cam.transform.position);
        }

        public void Hide()
        {
            if (_line != null) _line.SetActive(false);
        }

        private void Build()
        {
            // the built-in pipeline's always-included colour shader (what GL lines use)
            Shader shader = Shader.Find("Hidden/Internal-Colored") ?? Shader.Find("Sprites/Default");
            if (shader == null)
            {
                SlabMoverPlugin.Log.LogWarning("No shader for the turn line; distances show in the panel only.");
                return;
            }
            _line = new GameObject("SlabMover turn line");
            Object.DontDestroyOnLoad(_line);
            _renderer = _line.AddComponent<LineRenderer>();
            _renderer.material = new Material(shader);
            _renderer.positionCount = 2;
            _renderer.widthMultiplier = 0.12f;
            _renderer.useWorldSpace = true;
            _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _renderer.receiveShadows = false;

            var labelObject = new GameObject("SlabMover turn label");
            labelObject.transform.SetParent(_line.transform, false);
            _label = labelObject.AddComponent<TextMesh>();
            Font font = null;
            foreach (string name in new[] { "Arial.ttf", "LegacyRuntime.ttf" }) // TaleSpire's Unity has Arial; asking for the other logs an error
            {
                try { font = Resources.GetBuiltinResource<Font>(name); } catch { /* not in this Unity */ }
                if (font != null) break;
            }
            if (font != null)
            {
                _label.font = font;
                labelObject.GetComponent<MeshRenderer>().material = font.material;
            }
            _label.anchor = TextAnchor.LowerCenter;
            _label.alignment = TextAlignment.Center;
            _label.characterSize = 0.08f;
            _label.fontSize = 48;
        }
    }
}
