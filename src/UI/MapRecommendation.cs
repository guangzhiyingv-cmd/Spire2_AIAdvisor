using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Runs;

namespace AlphaDefectAdvisor;

internal sealed class MapRecommendation
{
    private NMapCircleVfx? ring;
    private ShaderMaterial? ink;

    public void Show(RunState state, MapPoint? point)
    {
        var map = NMapScreen.Instance;
        if (point == null || point.PointType is MapPointType.Ancient or MapPointType.Boss ||
            map is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } ||
            !map._mapPointDictionary.TryGetValue(point.coord, out var node) || node is not NNormalMapPoint ||
            !ReferenceEquals(node.Point, point) || node.State != MapPointState.Travelable || !node.IsEnabled) {
            Clear();
            return;
        }
        if (GodotObject.IsInstanceValid(ring) && ring!.GetParent() == node) return;
        Clear();
        ring = NMapCircleVfx.Create(state, point.coord, playAnim: false);
        if (ring == null) return;
        ring.Name = "AdvisorRecommendedRoute";
        ring.MouseFilter = Control.MouseFilterEnum.Ignore;
        node.AddChild(ring);
        ring.Position += node.PivotOffset;
        node.MoveChild(ring, node.VoteContainer.GetIndex());
        var image = ring.GetNode<TextureRect>("TextureRect");
        image.MouseFilter = Control.MouseFilterEnum.Ignore;
        // Recolor the native ink itself. Multiplying the black brush texture by red leaves it black.
        ink ??= new ShaderMaterial { Shader = new Shader { Code = """
            shader_type canvas_item;
            uniform vec4 campfire_ink : source_color;
            void fragment() {
                COLOR.rgb = campfire_ink.rgb;
            }
            """ } };
        ink.SetShaderParameter("campfire_ink", new Color("5a201a"));
        image.Material = ink;
        ring.Modulate = new Color(1f, 1f, 1f, 0.60f);
    }

    public void Clear()
    {
        if (GodotObject.IsInstanceValid(ring)) {
            ring!.Hide();
            ring.QueueFree();
        }
        ring = null;
    }
}
