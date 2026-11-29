#!/usr/bin/env node

import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";

const exe = fileURLToPath(new URL("./herdr-codebuddy.exe", import.meta.url));
const child = spawn(exe, process.argv.slice(2), { stdio: "inherit" });
process.on("SIGINT", () => {}); // Windows delivers Ctrl+C to the attached child too.
child.once("error", error => {
  console.error(error.code === "ENOENT" ? "Build the Windows launcher with .\\build.ps1 first." : error.message);
  process.exitCode = 1;
});
child.once("exit", code => { process.exitCode = code ?? 1; });
