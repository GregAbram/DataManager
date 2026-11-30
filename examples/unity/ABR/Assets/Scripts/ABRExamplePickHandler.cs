using IVLab.ABREngine;
using UnityEngine;

// What the example does with a pick (ABRPicker, right-click): toggles the
// highlight on the glyph, line or surface clicked, and says what it was. For a
// triangle surface coloured by a scalar, it also gives that scalar's value at
// the point clicked.
public class ABRExamplePickHandler : ABRPicker.ABRPickHandler
{
    // The last pick, for the status line.
    public string Last { get; private set; } = "";

    public override void onPick(ABRPicker.ABRPick pick)
    {
        IDataImpression idi = ABREngine.Instance.GetDataImpression(pick.guid);
        if (idi == null || !pick.abrGameObject.TryGetComponent<EncodedGameObject>(out EncodedGameObject ego))
        {
            return;
        }

        string what;
        if (idi is SimpleGlyphDataImpression gdi)
        {
            gdi.toggleHilite(ego, pick.id);
            what = "glyph " + pick.id;
        }
        else if (idi is SimpleLineDataImpression ldi)
        {
            ldi.toggleHilite(pick.id);
            what = "line " + pick.id;
        }
        else if (idi is SimpleSurfaceDataImpression sdi)
        {
            sdi.toggleHilite();
            what = "surface, triangle " + pick.id;
            if (pick.dataset != null && sdi.colorVariable != null &&
                pick.dataset.info.meshTopology == DataTopology.Triangles &&
                new SurfaceDatasetAccessor(pick.dataset, sdi).GetScalarValue(pick.id, pick.barycentric_weights, out float value))
            {
                what += $", {System.IO.Path.GetFileName(sdi.colorVariable.Path)} = {value:G4}";
            }
        }
        else
        {
            return;
        }

        string data = pick.dataset != null ? pick.dataset.dataPath : idi.GetKeyData()?.Path;
        Last = $"Picked {what} of {data}";
        Debug.Log($"[ABRExample] {Last} at {pick.point}");
        ABREngine.Instance.Render();
    }
}
