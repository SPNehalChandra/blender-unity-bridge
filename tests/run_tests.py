"""End-to-end test with real Blender and Unity, in a throwaway project.
    python tests/run_tests.py --blender <blender.exe> --unity <Unity.exe> --project <new folder> [--urp 17.3.0]"""
import argparse, json, pathlib, shutil, subprocess, sys

here = pathlib.Path(__file__).resolve().parent
p = argparse.ArgumentParser()
for name in ("blender", "unity", "project"):
    p.add_argument("--" + name, required=True)
p.add_argument("--urp", help="URP package version for this Unity, such as 17.3.0")
a = p.parse_args()
project = pathlib.Path(a.project).resolve()
if project.exists():
    sys.exit(f"{project} already exists; give a new folder.")
for d in ("Assets/Editor", "ProjectSettings", "Packages"):
    (project / d).mkdir(parents=True)
packages = {f"com.unity.modules.{m}": "1.0.0" for m in ("physics", "audio", "jsonserialize", "ui")}
if a.urp:
    packages["com.unity.render-pipelines.universal"] = a.urp
    (project / "Assets/csc.rsp").write_text("-define:TEST_URP")
(project / "Packages/manifest.json").write_text(json.dumps({"dependencies": packages}))
shutil.copy(here / "BridgeTest.cs", project / "Assets/Editor")
(project / "Assets/Editor/BlenderUnityBridge").mkdir()
shutil.copy(here.parent / "unity/BridgeBuilder.cs", project / "Assets/Editor/BlenderUnityBridge")
(project / "Assets/DoorHinge.cs").write_text("public class DoorHinge : UnityEngine.MonoBehaviour {}")


def blender(step):
    r = subprocess.run([a.blender, "-b", "--factory-startup", "--python-exit-code", "1", "--python", str(here / "scene.py"),
                        "--", str(project), step], capture_output=True, text=True, encoding="utf-8", errors="replace")
    if "SCENE OK" not in r.stdout:
        sys.exit(f"Blender {step} failed\n{r.stdout[-4000:]}\n{r.stderr[-4000:]}")
    print(f"blender {step}: ok")


def unity(method):
    log = project / f"{method}.log"
    r = subprocess.run([a.unity, "-batchmode", "-nographics", "-projectPath", str(project),
                        "-executeMethod", "BridgeTest." + method, "-logFile", str(log)])
    text = log.read_text(encoding="utf-8", errors="replace")
    lines = [l for l in text.splitlines() if "TEST FAILED" in l or "error CS" in l or "Exception:" in l]
    print(f"unity {method}: {'ok' if r.returncode == 0 else 'FAILED'}", *lines[:25], sep="\n  ")
    return r.returncode == 0


ok = not a.urp or unity("Pipeline")
blender("first")
ok &= unity("First")
(project / "Assets/LootChest.cs").write_text("public class LootChest : UnityEngine.MonoBehaviour {}")
ok &= unity("Edit")
blender("second")
ok &= unity("Second")
blender("reset")
ok &= unity("Reset")
print("PASSED" if ok else "FAILED")
sys.exit(not ok)
