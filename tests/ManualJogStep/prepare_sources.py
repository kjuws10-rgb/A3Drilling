"""Copy only named, exact managed declarations; never imports or loads a device assembly."""
from pathlib import Path
import hashlib, json, re

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
OUTPUT = HERE / "obj"
OUTPUT.mkdir(exist_ok=True)

def declaration(path, marker):
    data = (ROOT / path).read_bytes()
    source = data.decode("utf-8-sig")
    start = source.index(marker)
    opening = source.index("{", start)
    depth = 0
    # Skip strings, chars and comments so braces in messages do not alter the source span.
    tokens = re.compile(r'@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'|//[^\r\n]*|/\*[\s\S]*?\*/|[{}]')
    for token in tokens.finditer(source, opening):
        if token.group() == "{": depth += 1
        elif token.group() == "}":
            depth -= 1
            if depth == 0:
                end = token.end()
                block = source[start:end]
                return block, {"path": path, "marker": marker, "sourceSha256": hashlib.sha256(data).hexdigest(),
                    "startLine": source.count("\n", 0, start) + 1, "endLine": source.count("\n", 0, end) + 1,
                    "declarationSha256": hashlib.sha256(block.encode("utf-8")).hexdigest()}
    raise ValueError(f"Unclosed declaration: {path}: {marker}")

groups = {
    "Drilling.Common.Motion": [
        ("Drilling.Common/Motion/CMotionManager.cs", "public enum EN_MANUAL_STAGE_AXIS"),
        ("Drilling.Common/Motion/CMotionManager.cs", "public sealed record ST_MANUAL_STAGE_SIMULATION_AXIS"),
        ("Drilling.Common/Motion/CMotionManager.cs", "public sealed class CManualStageMotionSimulation"),
        ("Drilling.Common/Motion/CMotionManager.cs", "public sealed class CTrapezoidalMotion")],
    "Drilling.Common.Interface": [("Drilling.Common/Interface/CInterfaceManager.cs", "public enum EN_COMM_STATE")],
    "Drilling.Common.Managers": [("Drilling.Common/Managers/CRecipeManager.cs", "public enum EN_RECIPE_DATA_TYPE")],
    "Drilling.UI.Menu.Menus": [("Drilling.UI/Menu/Menus/CMenuMain.cs", "public sealed record ST_MOTOR_STATUS_ITEM")]
}
text = ["// Exact production declaration projections; no manager/driver instantiation.\n#nullable enable\nusing System.Diagnostics;\n"]
records = []
for namespace, inputs in groups.items():
    text.append("namespace " + namespace + " {\n")
    for path, marker in inputs:
        block, record = declaration(path, marker)
        text.append(block + "\n")
        records.append(record)
    text.append("}\n")
generated = "".join(text)
path = OUTPUT / "ProductionProjections.g.cs"
if not path.exists() or path.read_bytes().decode("utf-8") != generated:
    path.write_text(generated, encoding="utf-8", newline="")
(OUTPUT / "production-projection.json").write_text(json.dumps({"scope": "Exact source spans; namespace/import envelope only", "declarations": records,
    "generatedSha256": hashlib.sha256(path.read_bytes()).hexdigest()}, ensure_ascii=False, indent=2), encoding="utf-8")
