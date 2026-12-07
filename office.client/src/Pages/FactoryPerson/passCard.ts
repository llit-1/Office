// keys of the Russian layout that sit where A-F are
const russianLayout: Record<string, string> = { Ф: "A", И: "B", С: "C", В: "D", У: "E", А: "F" };

/** Upper-case hex as typed: Russian-layout letters mapped, everything else dropped. */
export function cleanPassCard(value: string): string {
  return [...value.toUpperCase()]
    .map((char) => russianLayout[char] ?? char)
    .join("")
    .replace(/[^0-9A-F]/g, "");
}

/** What is stored: the reader gives eight digits, the SKUD knows the last six. */
export function passCardToSave(value: string | null | undefined): string | null {
  const hex = cleanPassCard(value ?? "");
  return (hex.length === 8 ? hex.slice(2) : hex) || null;
}
