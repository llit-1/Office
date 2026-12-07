import { del, get, getApiBaseUrl, post, put } from "../../Services/api";
import type {
  StudyMenu,
  StudyMenuCategory,
  StudyMenuImportResult,
  StudyMenuItem,
  StudyMenuItemForm,
} from "./studyMenu.types";

const BASE = "/StudyMenu";
const IMPORT_TIMEOUT_MS = 5 * 60_000;

/** Публичное меню: открывается и без входа, поэтому ни обновления сессии, ни переброса на вход. */
export function fetchPublicStudyMenu() {
  return get<StudyMenu>(`${BASE}/menu`, { skipAuthRefresh: true, skipAuthRedirect: true });
}

export function fetchEditorStudyMenu() {
  return get<StudyMenu>(`${BASE}/editor`);
}

export type StudyMenuImageSize = "full" | "thumb";

type ImageOwner = Pick<StudyMenuItem, "id" | "imageVersion">;

function studyMenuImagePath(item: ImageOwner, size: StudyMenuImageSize) {
  const sizeQuery = size === "thumb" ? "&size=thumb" : "";
  return `${BASE}/items/${item.id}/image?v=${item.imageVersion}${sizeQuery}`;
}

/** Карточке каталога хватает превью, окну позиции и редактору нужно полное фото. */
export function studyMenuImageUrl(item: ImageOwner, size: StudyMenuImageSize = "full") {
  if (!item.imageVersion) return null;
  return `${getApiBaseUrl()}${studyMenuImagePath(item, size)}`;
}

/**
 * Фото скрытой позиции сервер отдаёт только редактору. <img> не умеет слать заголовок с токеном,
 * а токен в адресе оседает в логах IIS, поэтому такое фото грузится запросом и показывается из blob.
 */
export function loadStudyMenuImage(item: ImageOwner, size: StudyMenuImageSize) {
  return get<Blob>(studyMenuImagePath(item, size), { responseType: "blob", skipAuthRedirect: true });
}

export function createStudyMenuItem(form: StudyMenuItemForm) {
  return post<StudyMenuItem>(`${BASE}/items`, form);
}

export function updateStudyMenuItem(itemId: number, form: StudyMenuItemForm) {
  return put<StudyMenuItem>(`${BASE}/items/${itemId}`, form);
}

export function deleteStudyMenuItem(itemId: number) {
  return del<void>(`${BASE}/items/${itemId}`);
}

export function uploadStudyMenuImage(itemId: number, image: Blob, thumbnail: Blob) {
  const body = new FormData();
  body.append("file", image, "photo.webp");
  body.append("thumbnail", thumbnail, "thumbnail.webp");
  // Общий клиент по умолчанию шлёт JSON, и axios тогда переводит FormData в JSON: сервер ответит 415.
  return put<StudyMenuItem>(`${BASE}/items/${itemId}/image`, body, {
    headers: { "Content-Type": "multipart/form-data" },
  });
}

export function deleteStudyMenuImage(itemId: number) {
  return del<StudyMenuItem>(`${BASE}/items/${itemId}/image`);
}

export function reorderStudyMenuItems(ids: readonly number[]) {
  return put<void>(`${BASE}/items/order`, { ids });
}

export function createStudyMenuCategory(title: string, parentId: number | null) {
  return post<StudyMenuCategory>(`${BASE}/categories`, { title, parentId });
}

export function renameStudyMenuCategory(categoryId: number, title: string) {
  return put<StudyMenuCategory>(`${BASE}/categories/${categoryId}`, { title, parentId: null });
}

export function deleteStudyMenuCategory(categoryId: number) {
  return del<void>(`${BASE}/categories/${categoryId}`);
}

export function reorderStudyMenuCategories(parentId: number | null, ids: readonly number[]) {
  return put<void>(`${BASE}/categories/order`, { parentId, ids });
}

export function importStudyMenuFromTilda() {
  return post<StudyMenuImportResult>(`${BASE}/import/tilda`, undefined, { timeout: IMPORT_TIMEOUT_MS });
}
