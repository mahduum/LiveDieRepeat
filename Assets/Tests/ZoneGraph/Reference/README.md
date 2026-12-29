# Reference roads

- `roads.json`: the roads of the test scene, in Unity axes and metres. The Unity test scene (Tools > ZoneGraph > Rebuild Test
  Scene), the baseline tests and the Unreal export all read this file.
- `unreal_reference.json`: lanes and links that the stock ZoneGraph builder of Unreal 5.8.3 makes from `roads.json`
  (default build settings; the builder source is the same in 5.9.0). Compared with the baked Unity graph by `UnrealReferenceTests`.

Differences between the two inputs, by necessity:

- Unreal has no hand-drawn junction paths, so each junction path is its own spline shape there. Links between junction
  paths are therefore not compared.
- Unreal splines have no closed flag, so the ring repeats its first point.

After changing `roads.json`, rebuild the test scene and export again: create an Unreal 5.8 editor module from the files in
`UnrealExporter~`, then run

    UnrealEditor-Cmd.exe ZGExport.uproject -run=ZGExport -In=<roads.json> -Out=<unreal_reference.json>

## Junctions and snapping

- `junctions.json`: road ends and polygon junctions, among them 48 random ones; `unreal_junctions.json`: what the same Unreal builder makes
  from them. Compared by `UnrealJunctionTests`. The exporter reads `junctions` from its input as polygon zone shapes.
- The crossings are deliberately uneven. In a perfectly symmetrical one several lanes are equally good candidates, and rounding errors decide in
  Unreal. The Unity builder has a fixed rule for those cases (`SymmetricalCrossing_DoesNotDependOnItsRotation`).
- One intended difference: a tag on the junction itself does not link car lanes with pedestrian lanes. `UnrealJunctionTests` ignores the links that
  Unreal makes only through that tag.
