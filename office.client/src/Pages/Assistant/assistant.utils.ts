const THOUSAND = 1_000;
const MILLION = 1_000_000;

const compactNumber = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 1 });

/** 950 → «950», 12 400 → «12,4 тыс.», 1 000 000 → «1 млн». */
const BYTES_IN_KB = 1024;

/** Размер файла для плитки: «812 Б», «14 КБ», «2,4 МБ». */
export function formatFileSize(bytes: number) {
  if (bytes < BYTES_IN_KB) return `${bytes} Б`;
  if (bytes < BYTES_IN_KB * BYTES_IN_KB) return `${Math.round(bytes / BYTES_IN_KB)} КБ`;
  return `${(bytes / BYTES_IN_KB / BYTES_IN_KB).toLocaleString("ru-RU", { maximumFractionDigits: 1 })} МБ`;
}

export function formatTokens(tokens: number) {
  if (Math.abs(tokens) < THOUSAND) return String(Math.round(tokens));
  if (Math.abs(tokens) < MILLION) return `${compactNumber.format(tokens / THOUSAND)} тыс.`;
  return `${compactNumber.format(tokens / MILLION)} млн`;
}

export function remainingTokens(usage: { used: number; limit: number }) {
  return Math.max(0, usage.limit - usage.used);
}

/** Пустое поле значит «по умолчанию», иначе целое неотрицательное число токенов. */
export function parseLimitInput(value: string): { ok: true; limit: number | null } | { ok: false } {
  const normalized = value.replace(/\s/g, "");
  if (!normalized) return { ok: true, limit: null };
  if (!/^\d+$/.test(normalized)) return { ok: false };
  return { ok: true, limit: Number(normalized) };
}

export type FileKind = "excel" | "word" | "pdf" | "text";

/** Формат файла по расширению: от него зависит цвет метки. */
export function fileKindOf(fileName: string): { kind: FileKind; label: string } {
  const extension = fileName.includes(".") ? fileName.slice(fileName.lastIndexOf(".") + 1).toLowerCase() : "";
  const label = extension.toUpperCase().slice(0, 4) || "ФАЙЛ";

  if (["xlsx", "xlsm", "xls", "csv"].includes(extension)) return { kind: "excel", label };
  if (["docx", "docm", "doc"].includes(extension)) return { kind: "word", label };
  if (extension === "pdf") return { kind: "pdf", label };
  return { kind: "text", label };
}

const timeFormat = new Intl.DateTimeFormat("ru-RU", { hour: "2-digit", minute: "2-digit" });
const dayFormat = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short" });

/** Сегодняшний чат показывает время, остальные день и месяц. */
export function formatChatDate(iso: string, now = new Date()) {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return "";
  return date.toDateString() === now.toDateString() ? timeFormat.format(date) : dayFormat.format(date).replace(".", "");
}
