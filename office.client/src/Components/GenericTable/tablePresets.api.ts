import { get, put } from "../../Services/api";

interface TablePresetsResponse {
  presets: unknown;
}

/** Пресеты таблицы вошедшего пользователя; null — пресетов на сервере ещё нет. */
export async function fetchTablePresets(key: string): Promise<unknown> {
  const response = await get<TablePresetsResponse | null | undefined>("/TablePresets", { params: { key } });
  return response?.presets ?? null;
}

export async function saveTablePresets(key: string, presets: unknown): Promise<void> {
  await put("/TablePresets", { key, presets });
}
