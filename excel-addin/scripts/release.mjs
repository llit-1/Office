// Builds the add-in into the portal's static files.
//   node scripts/release.mjs [siteUrl]
// siteUrl defaults to https://portal.ludilove.ru/excel/
// Output: ../office.client/public/excel/ (copied to wwwroot by the portal build;
// Office.Server serves it without login and with Office-friendly frame-ancestors).
import { execSync } from "node:child_process";
import { cpSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";

const PROD_ID = "6c1f7e1a-3d0b-4b8e-9c55-2f4e8a7d9b31"; // differs from the dev manifest's id
const site = new URL(process.argv[2] ?? "https://portal.ludilove.ru/excel/");
if (site.protocol !== "https:") throw new Error("Office add-ins must be served over https");
const base = site.href.endsWith("/") ? site.href : site.href + "/";
const origin = site.origin;

const root = new URL("../", import.meta.url);
const out = new URL("../office.client/public/excel/", root);

execSync("npx vite build", { cwd: root, stdio: "inherit" });

rmSync(out, { recursive: true, force: true });
mkdirSync(out, { recursive: true });
cpSync(new URL("dist/", root), out, { recursive: true });

// ---- manifest.xml: dev template with the site URL and a production id ----
let manifest = readFileSync(new URL("manifest.xml", root), "utf8")
  .replace(/<Id>[^<]+<\/Id>/, `<Id>${PROD_ID}</Id>`)
  .replace("<AppDomain>https://localhost:3000</AppDomain>", `<AppDomain>${origin}</AppDomain>`)
  .replaceAll("https://localhost:3000/", base);
if (manifest.includes("localhost")) throw new Error("manifest still references localhost");
writeFileSync(new URL("manifest.xml", out), manifest);

// ---- Windows installer / uninstaller (per-user, no admin rights) ----
const REG = "HKCU\\Software\\Microsoft\\Office\\16.0\\WEF\\Developer";
const crlf = (s) => s.replace(/\r?\n/g, "\r\n");
writeFileSync(
  new URL("install.cmd", out),
  crlf(`@echo off
chcp 65001 >nul
setlocal
rem Registers the "DeepSeek для Excel" add-in for the current Windows user.
set "URL=${base}manifest.xml"
set "DIR=%LOCALAPPDATA%\\DeepSeekExcel"
if not exist "%DIR%" mkdir "%DIR%"
rem Always take the manifest from the portal: a manifest.xml lying next to this file may be stale.
curl -fsSL "%URL%" -o "%DIR%\\manifest.xml"
if errorlevel 1 goto :fail
reg add "${REG}" /v "${PROD_ID}" /t REG_SZ /d "%DIR%\\manifest.xml" /f >nul
if errorlevel 1 goto :fail
echo.
echo Готово. Перезапустите Excel: кнопка DeepSeek появится на вкладке "Главная".
echo.
pause
exit /b 0
:fail
echo.
echo Не удалось установить надстройку. Проверьте, что открывается %URL%
echo.
pause
exit /b 1
`),
);
writeFileSync(
  new URL("uninstall.cmd", out),
  crlf(`@echo off
chcp 65001 >nul
reg delete "${REG}" /v "${PROD_ID}" /f >nul 2>&1
del /q "%LOCALAPPDATA%\\DeepSeekExcel\\manifest.xml" >nul 2>&1
echo Надстройка удалена. Перезапустите Excel.
pause
`),
);

console.log(`\nRelease ready: office.client/public/excel/  (for ${base})`);
console.log(`Installer link for users: ${base}install.cmd`);
