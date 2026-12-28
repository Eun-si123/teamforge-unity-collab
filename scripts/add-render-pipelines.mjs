// Adds URP and HDRP to the disposable test project, for the tests in
// unity-project/Assets/SurfacePipelines, and ProBuilder for its own. See unity-project/README.md.
import { readFile, writeFile } from "node:fs/promises";

const manifestPath = new URL("../unity-project/Packages/manifest.json", import.meta.url);
const manifest = JSON.parse(await readFile(manifestPath, "utf8"));
for (const pipeline of ["high-definition", "universal"])
  manifest.dependencies[`com.unity.render-pipelines.${pipeline}`] = "17.3.0";
manifest.dependencies["com.unity.probuilder"] = "6.0.4";
await writeFile(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`);
