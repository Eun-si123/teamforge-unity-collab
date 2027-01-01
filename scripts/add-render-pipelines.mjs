// Adds URP and HDRP to the disposable test project, for the tests in
// unity-project/Assets/SurfacePipelines, and ProBuilder, Timeline, Visual Scripting and the 2D and glTF importers for their own. See unity-project/README.md.
import { readFile, writeFile } from "node:fs/promises";

const manifestPath = new URL("../unity-project/Packages/manifest.json", import.meta.url);
const manifest = JSON.parse(await readFile(manifestPath, "utf8"));
for (const pipeline of ["high-definition", "universal"])
  manifest.dependencies[`com.unity.render-pipelines.${pipeline}`] = "17.3.0";
manifest.dependencies["com.unity.probuilder"] = "6.0.4";
manifest.dependencies["com.unity.2d.aseprite"] = "1.1.9";
manifest.dependencies["com.unity.2d.psdimporter"] = "9.0.3";
manifest.dependencies["com.unity.cloud.gltfast"] = "6.15.1";
manifest.dependencies["com.unity.timeline"] = "1.8.10";
manifest.dependencies["com.unity.visualscripting"] = "1.9.12";
await writeFile(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`);
