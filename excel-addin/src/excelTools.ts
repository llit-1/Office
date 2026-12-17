// Excel tools exposed to the model. Each tool: schema (validated before running,
// sent to the model as JSON Schema) and an implementation via Office.js.
// Excel 2016 without a subscription has only ExcelApi 1.1: tools and fields that need
// more are not offered there, and the rest fall back to 1.1 calls.
import { s, omitFields, type Schema } from "./schema";
import type { ToolDef } from "./portal";

const MAX_READ_CELLS = 5000;
const MAX_WRITE_CELLS = 20000;

/** Is this ExcelApi requirement set available in the running Excel? */
export function api(version: string): boolean {
  try {
    return Office.context.requirements.isSetSupported("ExcelApi", version);
  } catch {
    return false;
  }
}

const sheetField = s
  .string()
  .optional()
  .describe("Worksheet name. Omit to use the active sheet. Can also be given inside address as 'Sheet1!A1:B2'.");
const addressField = s.string().describe("A1-style address, e.g. 'A1', 'B2:D20', 'A:A' or 'Sheet1!A1:C5'.");

type Cell = string | number | boolean | null;

// ---------- helpers ----------

function splitAddress(sheet: string | undefined, address: string): { sheet?: string; address: string } {
  const bang = address.lastIndexOf("!");
  if (bang >= 0) {
    let s = address.slice(0, bang).trim();
    if (s.startsWith("'") && s.endsWith("'")) s = s.slice(1, -1).replace(/''/g, "'");
    return { sheet: s, address: address.slice(bang + 1).trim() };
  }
  return { sheet, address: address.trim() };
}

function getSheet(ctx: Excel.RequestContext, name?: string): Excel.Worksheet {
  return name ? ctx.workbook.worksheets.getItem(name) : ctx.workbook.worksheets.getActiveWorksheet();
}

function getRange(ctx: Excel.RequestContext, sheet: string | undefined, address: string): Excel.Range {
  const p = splitAddress(sheet, address);
  return getSheet(ctx, p.sheet).getRange(p.address);
}

/** "A:C", "$B:$B", "3:7" — whole columns or rows. */
function isUnbounded(address: string): boolean {
  const local = address.slice(address.lastIndexOf("!") + 1).replace(/\$/g, "").trim();
  return /^[A-Z]+(:[A-Z]+)?$/i.test(local) || /^\d+(:\d+)?$/.test(local);
}

function colLetters(n: number): string {
  let s = "";
  for (n += 1; n > 0; n = Math.floor((n - 1) / 26)) s = String.fromCharCode(65 + ((n - 1) % 26)) + s;
  return s;
}

/** Parses the top-left cell of a loaded address like "Sheet1!B2:D5" -> {row:1,col:1}. */
function topLeft(address: string): { row: number; col: number } {
  const local = address.slice(address.lastIndexOf("!") + 1).split(":")[0].replace(/\$/g, "");
  const m = /^([A-Z]+)?(\d+)?$/i.exec(local);
  if (!m) return { row: 0, col: 0 };
  let col = 0;
  for (const ch of (m[1] ?? "A").toUpperCase()) col = col * 26 + (ch.charCodeAt(0) - 64);
  return { row: (m[2] ? parseInt(m[2], 10) : 1) - 1, col: col - 1 };
}

function cellName(row: number, col: number): string {
  return `${colLetters(col)}${row + 1}`;
}

// ---------- tool definitions ----------

const schemas: Record<string, Schema> = {
  get_workbook_info: s.object({}),
  read_range: s.object({
      sheet: sheetField,
      address: addressField,
      include_formulas: s.boolean().optional().describe("Also return formulas of cells that contain them (default true)."),
      include_number_formats: s.boolean().optional().describe("Also return number formats (default false)."),
    }),
  write_range: s.object({
      sheet: sheetField,
      address: addressField.describe("Top-left cell (e.g. 'B2') or a range whose size matches values."),
      values: s
        .array(s.array(s.union([s.string(), s.number(), s.boolean(), s.null()]), { min: 1 }), { min: 1 })
        .describe("2D array, rows of cells. Strings starting with '=' are written as formulas (use English function names and comma separators, e.g. '=SUM(A1:A10)'). null clears a cell."),
    }),
  format_range: s.object({
      sheet: sheetField,
      address: addressField,
      bold: s.boolean().optional(),
      italic: s.boolean().optional(),
      font_color: s.string().optional().describe("Hex color like '#1F4E79'."),
      fill_color: s.string().optional().describe("Hex color like '#DDEBF7', or 'none' to remove fill."),
      font_size: s.number().optional(),
      number_format: s.string().optional().describe("Excel number format, e.g. '#,##0.00', '0%', 'dd.mm.yyyy'."),
      horizontal_alignment: s.enum(["Left", "Center", "Right", "General"]).optional(),
      wrap_text: s.boolean().optional(),
      borders: s.boolean().optional().describe("true = thin borders on all cell edges, false = remove borders."),
      autofit_columns: s.boolean().optional(),
      column_width: s.number().optional().describe("Column width in points."),
    }),
  clear_range: s.object({
      sheet: sheetField,
      address: addressField,
      what: s.enum(["contents", "formats", "all"]).describe("What to clear."),
    }),
  manage_sheet: s.object({
      action: s.enum(["add", "rename", "delete", "activate"]),
      name: s.string().describe("Sheet name (for add: name of the new sheet)."),
      new_name: s.string().optional().describe("New name, for action=rename."),
    }),
  create_table: s.object({
      sheet: sheetField,
      address: addressField,
      has_headers: s.boolean(),
      name: s.string().optional(),
      style: s.string().optional().describe("Table style, e.g. 'TableStyleMedium2'."),
    }),
  create_chart: s.object({
      sheet: sheetField,
      data_address: addressField.describe("Source data range including headers."),
      chart_type: s.enum(["ColumnClustered", "BarClustered", "Line", "LineMarkers", "Pie", "Doughnut", "Area", "XYScatter"]),
      title: s.string().optional(),
      position_cell: s.string().optional().describe("Top-left cell where the chart is placed, e.g. 'H2'."),
    }),
  sort_range: s.object({
      sheet: sheetField,
      address: addressField.describe("Data range to sort (include headers if has_headers=true)."),
      column_index: s.number({ int: true, min: 0 }).describe("0-based column index inside the range to sort by."),
      ascending: s.boolean(),
      has_headers: s.boolean(),
    }),
  select_range: s.object({ sheet: sheetField, address: addressField }),
};

export type ToolName =
  | "get_workbook_info"
  | "read_range"
  | "write_range"
  | "format_range"
  | "clear_range"
  | "manage_sheet"
  | "create_table"
  | "create_chart"
  | "sort_range"
  | "select_range";

const descriptions: Record<ToolName, string> = {
  get_workbook_info:
    "Overview of the workbook: sheets with used ranges and a preview of their first rows, tables, named ranges, active sheet and current selection. Call this first when you do not know the workbook structure.",
  read_range: `Read cell values (and formulas) of a range. At most ${MAX_READ_CELLS} cells per call; read large data in chunks.`,
  write_range: "Write values and/or formulas into cells. Overwrites existing content.",
  format_range: "Apply formatting to a range: font, fill, number format, alignment, borders, column width.",
  clear_range: "Clear contents, formats or both from a range.",
  manage_sheet: "Add, rename, delete or activate a worksheet.",
  create_table: "Convert a range into an Excel table (ListObject).",
  create_chart: "Create a chart from a data range.",
  sort_range: "Sort a range by one column.",
  select_range: "Select a range in the UI to show it to the user.",
};

/** Tools that change the workbook (require confirmation when enabled). */
export const WRITE_TOOLS = new Set<ToolName>([
  "write_range",
  "format_range",
  "clear_range",
  "manage_sheet",
  "create_table",
  "create_chart",
  "sort_range",
]);

/** Schema of a tool in this Excel, or null if the tool needs API it lacks. */
function schemaFor(name: ToolName): Schema | null {
  if (name === "sort_range" && !api("1.2")) return null;
  // Column width and autofit appeared in ExcelApi 1.2.
  if (name === "format_range" && !api("1.2")) return omitFields(schemas.format_range, ["column_width", "autofit_columns"]);
  return schemas[name];
}

/** Tools this Excel can run, in the shape the model gets them. Call after Office.onReady. */
export function availableTools(): ToolDef[] {
  return (Object.keys(descriptions) as ToolName[]).flatMap((name) => {
    const schema = schemaFor(name);
    return schema ? [{ name, description: descriptions[name], parameters: schema.json }] : [];
  });
}

export function isToolName(n: string): n is ToolName {
  return Object.prototype.hasOwnProperty.call(descriptions, n) && schemaFor(n as ToolName) !== null;
}

/** Validates raw JSON arguments. Returns parsed args or an error string. */
export function parseArgs(name: ToolName, raw: string): { ok: true; args: any } | { ok: false; error: string } {
  let obj: unknown;
  try {
    obj = raw.trim() ? JSON.parse(raw) : {};
  } catch (e) {
    return { ok: false, error: `Arguments are not valid JSON: ${(e as Error).message}` };
  }
  const schema = schemaFor(name);
  if (!schema) return { ok: false, error: `Tool ${name} is not available in this Excel version.` };
  const error = schema.check(obj, "");
  if (error) return { ok: false, error: `Invalid arguments: ${error}` };
  return { ok: true, args: obj };
}

// ---------- implementations ----------

export async function runTool(name: ToolName, a: any): Promise<unknown> {
  return Excel.run(async (ctx) => {
    switch (name) {
      case "get_workbook_info":
        return workbookInfo(ctx);

      case "read_range": {
        const range = getRange(ctx, a.sheet, a.address);
        // Whole columns/rows ("A:C", "1:5") are clipped to their used part;
        // bounded ranges are read exactly as requested.
        const target = isUnbounded(a.address) ? await usedPart(ctx, range) : range;
        if (!target) return { address: a.address, empty: true };
        target.load("address,rowCount,columnCount");
        await ctx.sync();
        const cells = target.rowCount * target.columnCount;
        if (cells > MAX_READ_CELLS)
          return { error: `Range ${target.address} has ${cells} cells, more than ${MAX_READ_CELLS}. Read it in smaller chunks.` };
        target.load("values,formulas,numberFormat");
        await ctx.sync();
        const out: Record<string, unknown> = { address: target.address, values: target.values };
        if (a.include_formulas !== false) {
          const tl = topLeft(target.address);
          const f: Record<string, string> = {};
          target.formulas.forEach((row, r) =>
            row.forEach((v, c) => {
              if (typeof v === "string" && v.startsWith("=")) f[cellName(tl.row + r, tl.col + c)] = v;
            }),
          );
          if (Object.keys(f).length) out.formulas = f;
        }
        if (a.include_number_formats) out.number_formats = target.numberFormat;
        return out;
      }

      case "write_range": {
        const values: Cell[][] = a.values;
        const cols = values[0].length;
        if (values.some((r) => r.length !== cols)) return { error: "All rows of values must have the same length." };
        if (values.length * cols > MAX_WRITE_CELLS) return { error: `Too many cells (max ${MAX_WRITE_CELLS} per call).` };
        const given = getRange(ctx, a.sheet, a.address);
        given.load("address,rowCount,columnCount");
        await ctx.sync();
        const single = given.rowCount === 1 && given.columnCount === 1;
        if (!single && (given.rowCount !== values.length || given.columnCount !== cols))
          return {
            error: `Address ${a.address} is ${given.rowCount}x${given.columnCount} but values are ${values.length}x${cols}. Give the top-left cell or a range of the same size.`,
          };
        const target = resized(given, values.length, cols);
        target.formulas = values.map((r) => r.map((v) => (v === null ? "" : v))) as any;
        target.load("address");
        target.select();
        await ctx.sync();
        return { ok: true, written: target.address };
      }

      case "format_range": {
        const range = getRange(ctx, a.sheet, a.address);
        // Validate size before queuing any change, so a rejected call changes nothing.
        range.load("rowCount,columnCount");
        await ctx.sync();
        if (a.number_format && range.rowCount * range.columnCount > MAX_WRITE_CELLS)
          return { error: `number_format can be applied to at most ${MAX_WRITE_CELLS} cells per call; use a smaller (bounded) range.` };
        const f = range.format;
        if (a.bold !== undefined) f.font.bold = a.bold;
        if (a.italic !== undefined) f.font.italic = a.italic;
        if (a.font_color) f.font.color = a.font_color;
        if (a.font_size) f.font.size = a.font_size;
        if (a.fill_color) a.fill_color === "none" ? f.fill.clear() : (f.fill.color = a.fill_color);
        if (a.number_format) {
          range.numberFormat = Array.from({ length: range.rowCount }, () => Array(range.columnCount).fill(a.number_format));
        }
        if (a.horizontal_alignment) f.horizontalAlignment = a.horizontal_alignment;
        if (a.wrap_text !== undefined) f.wrapText = a.wrap_text;
        if (a.borders !== undefined) {
          const edges = ["EdgeTop", "EdgeBottom", "EdgeLeft", "EdgeRight", "InsideVertical", "InsideHorizontal"] as const;
          for (const e of edges) {
            const b = f.borders.getItem(e as Excel.BorderIndex);
            b.style = a.borders ? "Continuous" : "None";
            if (a.borders) b.weight = "Thin";
          }
        }
        if (a.column_width && api("1.2")) f.columnWidth = a.column_width;
        if (a.autofit_columns && api("1.2")) f.autofitColumns();
        range.load("address");
        await ctx.sync();
        return { ok: true, formatted: range.address };
      }

      case "clear_range": {
        const range = getRange(ctx, a.sheet, a.address);
        const map = { contents: "Contents", formats: "Formats", all: "All" } as const;
        range.clear(map[a.what as keyof typeof map] as Excel.ClearApplyTo);
        range.load("address");
        await ctx.sync();
        return { ok: true, cleared: range.address, what: a.what };
      }

      case "manage_sheet": {
        const sheets = ctx.workbook.worksheets;
        if (a.action === "add") {
          const ws = sheets.add(a.name);
          ws.activate();
        } else if (a.action === "rename") {
          if (!a.new_name) return { error: "new_name is required for rename." };
          sheets.getItem(a.name).name = a.new_name;
        } else if (a.action === "delete") {
          sheets.getItem(a.name).delete();
        } else {
          sheets.getItem(a.name).activate();
        }
        await ctx.sync();
        return { ok: true, action: a.action, name: a.new_name ?? a.name };
      }

      case "create_table": {
        const p = splitAddress(a.sheet, a.address);
        const ws = getSheet(ctx, p.sheet);
        const table = ws.tables.add(ws.getRange(p.address), a.has_headers);
        if (a.name) table.name = a.name;
        if (a.style) table.style = a.style;
        table.load("name");
        await ctx.sync();
        return { ok: true, table: table.name };
      }

      case "create_chart": {
        const p = splitAddress(a.sheet, a.data_address);
        const ws = getSheet(ctx, p.sheet);
        const chart = ws.charts.add(a.chart_type as Excel.ChartType, ws.getRange(p.address), Excel.ChartSeriesBy.auto);
        if (a.title) chart.title.text = a.title;
        if (a.position_cell) chart.setPosition(a.position_cell);
        chart.load("name");
        await ctx.sync();
        return { ok: true, chart: chart.name };
      }

      case "sort_range": {
        const range = getRange(ctx, a.sheet, a.address);
        range.sort.apply([{ key: a.column_index, ascending: a.ascending }], false, a.has_headers);
        range.load("address");
        await ctx.sync();
        return { ok: true, sorted: range.address };
      }

      case "select_range": {
        const range = getRange(ctx, a.sheet, a.address);
        range.worksheet.activate();
        range.select();
        range.load("address");
        await ctx.sync();
        return { ok: true, selected: range.address };
      }
    }
  });
}

/** Range of rows x cols starting at the top-left cell of a loaded range (ExcelApi 1.1 only). */
function resized(range: Excel.Range, rows: number, cols: number): Excel.Range {
  const tl = topLeft(range.address);
  const address = rows === 1 && cols === 1
    ? cellName(tl.row, tl.col)
    : `${cellName(tl.row, tl.col)}:${cellName(tl.row + rows - 1, tl.col + cols - 1)}`;
  return range.worksheet.getRange(address);
}

/**
 * Used part of a range (pass worksheet.getRange() for a whole sheet), or null when it is empty. ExcelApi 1.4 has a null object for that;
 * before it getUsedRange throws on an empty sheet, so it gets its own sync.
 */
async function usedPart(ctx: Excel.RequestContext, range: Excel.Range): Promise<Excel.Range | null> {
  if (api("1.4")) {
    const used = range.getUsedRangeOrNullObject(true);
    used.load("address");
    await ctx.sync();
    return used.isNullObject ? null : used;
  }
  try {
    const used = api("1.2") ? range.getUsedRange(true) : range.getUsedRange();
    used.load("address");
    await ctx.sync();
    return used;
  } catch (e: any) {
    // Only "nothing used" means empty; a missing sheet or a bad address must reach the model.
    if (e?.code === "ItemNotFound" && (await exists(ctx, range))) return null;
    throw e;
  }
}

/** Does the range itself resolve (its sheet exists, the address is valid)? */
async function exists(ctx: Excel.RequestContext, range: Excel.Range): Promise<boolean> {
  try {
    range.load("address");
    await ctx.sync();
    return true;
  } catch {
    return false;
  }
}

/** Address of the current selection: several areas where Excel can tell, else the active one. */
async function selectionAddress(ctx: Excel.RequestContext): Promise<string> {
  try {
    const sel = api("1.9") ? ctx.workbook.getSelectedRanges() : ctx.workbook.getSelectedRange();
    sel.load("address");
    await ctx.sync();
    return sel.address;
  } catch {
    // Before ExcelApi 1.9 a selection of several areas cannot be read.
    return "unknown (several areas selected)";
  }
}

async function workbookInfo(ctx: Excel.RequestContext) {
  const wb = ctx.workbook;
  const sheets = wb.worksheets;
  sheets.load("items/name,items/visibility");
  const active = sheets.getActiveWorksheet();
  active.load("name");
  const names = wb.names;
  // NamedItem.formula is ExcelApi 1.7; value is there from 1.1.
  const namedField = api("1.7") ? "formula" : "value";
  names.load(`items/name,items/${namedField}`);
  await ctx.sync();
  const selection = await selectionAddress(ctx);
  const sheetInfo = api("1.4") ? await sheetsBatched(ctx, sheets) : await sheetsOneByOne(ctx, sheets);

  return {
    active_sheet: active.name,
    selection,
    sheets: sheetInfo,
    named_ranges: names.items.map((n) => ({ name: n.name, refers_to: (n as any)[namedField] })),
  };
}

/** ExcelApi 1.4+: all sheets in three round trips. */
async function sheetsBatched(ctx: Excel.RequestContext, sheets: Excel.WorksheetCollection) {
  const used = sheets.items.map((ws) => {
    const u = ws.getUsedRangeOrNullObject(true);
    u.load("address,rowCount,columnCount");
    const t = ws.tables;
    t.load("items/name");
    return { ws, u, t };
  });
  await ctx.sync();
  const rows = used.map(({ ws, u, t }) => {
    const preview = u.isNullObject ? null : resized(u, Math.min(u.rowCount, 3), Math.min(u.columnCount, 20));
    preview?.load("values");
    const tables = t.items.map((tb) => {
      const r = tb.getRange();
      r.load("address");
      return { name: tb.name, r };
    });
    return { ws, used: u.isNullObject ? null : u, preview, tables };
  });
  await ctx.sync();
  return rows.map(describeSheet);
}

/** ExcelApi 1.1: an empty sheet makes getUsedRange throw, so each sheet is read on its own. */
async function sheetsOneByOne(ctx: Excel.RequestContext, sheets: Excel.WorksheetCollection) {
  const sheetInfo = [];
  for (const ws of sheets.items) {
    const used = await usedPart(ctx, ws.getRange());
    const tables = ws.tables;
    tables.load("items/name");
    if (used) used.load("address,rowCount,columnCount");
    await ctx.sync();
    const preview = used ? resized(used, Math.min(used.rowCount, 3), Math.min(used.columnCount, 20)) : null;
    preview?.load("values");
    const tableRanges = tables.items.map((tb) => {
      const r = tb.getRange();
      r.load("address");
      return { name: tb.name, r };
    });
    await ctx.sync();
    sheetInfo.push(describeSheet({ ws, used, preview, tables: tableRanges }));
  }
  return sheetInfo;
}

function describeSheet(x: {
  ws: Excel.Worksheet;
  used: Excel.Range | null;
  preview: Excel.Range | null;
  tables: { name: string; r: Excel.Range }[];
}) {
  return {
    name: x.ws.name,
    visibility: x.ws.visibility,
    used_range: x.used ? x.used.address : null,
    rows: x.used ? x.used.rowCount : 0,
    columns: x.used ? x.used.columnCount : 0,
    first_rows_preview: x.preview ? x.preview.values : null,
    tables: x.tables.map((t) => ({ name: t.name, address: t.r.address })),
  };
}

/** Short context string attached to every user message. */
export async function selectionContext(): Promise<string> {
  try {
    return await Excel.run(async (ctx) => {
      const ws = ctx.workbook.worksheets.getActiveWorksheet();
      ws.load("name");
      await ctx.sync();
      return `[Excel context: active sheet "${ws.name}", selection ${await selectionAddress(ctx)}]`;
    });
  } catch {
    return "";
  }
}

export async function activeSheetName(): Promise<string> {
  return Excel.run(async (ctx) => {
    const ws = ctx.workbook.worksheets.getActiveWorksheet();
    ws.load("name");
    await ctx.sync();
    return ws.name;
  });
}
