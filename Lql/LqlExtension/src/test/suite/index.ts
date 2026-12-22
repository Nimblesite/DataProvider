import * as path from "path";
import * as fs from "fs";
import Mocha from "mocha";

function writeCoverageData(): void {
  const coverageData = (global as unknown as Record<string, unknown>).__coverage__;
  if (coverageData === undefined || coverageData === null) {
    return;
  }
  const nycOutputDir = path.resolve(__dirname, "../../../.nyc_output");
  fs.mkdirSync(nycOutputDir, { recursive: true });
  fs.writeFileSync(path.join(nycOutputDir, "coverage.json"), JSON.stringify(coverageData));
}

/** Every compiled test file under `dir`, nested folders included. */
function testFiles(dir: string): string[] {
  return fs
    .readdirSync(dir, { withFileTypes: true })
    .sort((a, b) => a.name.localeCompare(b.name))
    .flatMap((entry) => {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        return testFiles(full);
      }
      return entry.name.endsWith(".test.js") ? [full] : [];
    });
}

export function run(): Promise<void> {
  const mocha = new Mocha({
    ui: "tdd",
    color: true,
    timeout: 60000,
  });

  testFiles(__dirname).forEach((file) => mocha.addFile(file));

  return new Promise<void>((resolve, reject) => {
    try {
      mocha.run((failures: number) => {
        writeCoverageData();
        if (failures > 0) {
          reject(new Error(`${String(failures)} tests failed.`));
        } else {
          resolve();
        }
      });
    } catch (runErr: unknown) {
      reject(runErr instanceof Error ? runErr : new Error(String(runErr)));
    }
  });
}
