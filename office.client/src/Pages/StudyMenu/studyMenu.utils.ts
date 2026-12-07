import type { CompositionSegment, StudyMenuCategory, StudyMenuItem } from "./studyMenu.types";

const MARKUP_PATTERN = /\*\*(.+?)\*\*|==(.+?)==/gs;

/** Разбирает состав на куски для отрисовки React-элементами: HTML из базы на публичную страницу не попадает. */
export function parseCompositionLine(line: string): CompositionSegment[] {
  const segments: CompositionSegment[] = [];
  let cursor = 0;

  for (const match of line.matchAll(MARKUP_PATTERN)) {
    const start = match.index ?? 0;
    if (start > cursor) segments.push({ text: line.slice(cursor, start), style: "plain" });

    if (match[1] !== undefined) segments.push({ text: match[1], style: "bold" });
    else segments.push({ text: match[2] ?? "", style: "accent" });

    cursor = start + match[0].length;
  }

  if (cursor < line.length) segments.push({ text: line.slice(cursor), style: "plain" });
  return segments;
}

function normalizeForSearch(text: string) {
  return text.toLocaleLowerCase("ru-RU").replace(/ё/g, "е").trim();
}

export function getTopCategories(categories: readonly StudyMenuCategory[]) {
  return categories.filter((category) => category.parentId === null);
}

export function getSubcategories(categories: readonly StudyMenuCategory[], parentId: number) {
  return categories.filter((category) => category.parentId === parentId);
}

type ItemFilter = {
  categories: readonly StudyMenuCategory[];
  topCategoryId: number | null;
  subcategoryId: number | null;
  query: string;
};

function isInCategory(item: StudyMenuItem, filter: ItemFilter) {
  if (filter.subcategoryId !== null) return item.categoryIds.includes(filter.subcategoryId);
  if (filter.topCategoryId === null) return true;

  const allowed = new Set([
    filter.topCategoryId,
    ...getSubcategories(filter.categories, filter.topCategoryId).map((category) => category.id),
  ]);
  return item.categoryIds.some((categoryId) => allowed.has(categoryId));
}

/**
 * Поиск идёт по всему меню, без оглядки на категорию: так быстрее найти позицию для гостя.
 * Сначала совпадения в названии, за ними позиции, где слово нашлось в метке или составе.
 */
export function filterStudyMenuItems(items: readonly StudyMenuItem[], filter: ItemFilter) {
  const query = normalizeForSearch(filter.query);

  if (query) {
    const inTitle = items.filter((item) => normalizeForSearch(item.title).includes(query));
    const inDetails = items.filter((item) =>
      !inTitle.includes(item)
      && normalizeForSearch(`${item.mark} ${stripCompositionMarkup(item.composition)}`).includes(query));
    return [...inTitle, ...inDetails];
  }

  return items.filter((item) => isInCategory(item, filter));
}

export type CatalogSection = {
  id: number;
  title: string;
  items: StudyMenuItem[];
};

const UNCATEGORIZED_SECTION_ID = 0;

/** Разделы каталога по верхним категориям. Позиция без категории попадает в «Другое» в конце. */
export function groupByTopCategory(categories: readonly StudyMenuCategory[], items: readonly StudyMenuItem[]): CatalogSection[] {
  const topCategories = getTopCategories(categories);
  const sections = topCategories.map((category) => ({
    id: category.id,
    title: category.title,
    items: filterStudyMenuItems(items, { categories, topCategoryId: category.id, subcategoryId: null, query: "" }),
  }));

  const knownIds = new Set(categories.map((category) => category.id));
  const uncategorized = items.filter((item) => !item.categoryIds.some((categoryId) => knownIds.has(categoryId)));
  if (uncategorized.length > 0) sections.push({ id: UNCATEGORIZED_SECTION_ID, title: "Другое", items: uncategorized });

  return sections.filter((section) => section.items.length > 0);
}

/** Состав без разметки: для поиска и короткой строки в списке. */
export function stripCompositionMarkup(text: string) {
  return text.replace(MARKUP_PATTERN, (_whole, bold?: string, accent?: string) => bold ?? accent ?? "");
}

const ACCENT_LINE = /^==.*==$/;

/**
 * Подпись карточки в каталоге. У позиций с сайта после состава идёт короткое описание своими словами:
 * оно и отличает позицию, потому что «Основа» почти у всего хлеба одинаковая. Без описания берутся
 * подписанные строки состава подряд. Выделенные строки вроде «В продаже целиком» в подпись не идут.
 */
export function getCompositionPreview(text: string) {
  const lines = text.split("\n").map((line) => line.trim()).filter((line) => line && !ACCENT_LINE.test(line));
  const description = lines.find((line) => !line.startsWith("**"));
  if (description) return stripCompositionMarkup(description);

  return lines.map(stripCompositionMarkup).join(" · ");
}

export function formatCategoryPath(categories: readonly StudyMenuCategory[], categoryId: number) {
  const category = categories.find((candidate) => candidate.id === categoryId);
  if (!category) return "";
  if (category.parentId === null) return category.title;

  const parent = categories.find((candidate) => candidate.id === category.parentId);
  return parent ? `${parent.title} / ${category.title}` : category.title;
}

/** Подпись категорий позиции. Категория, у которой выбрана и подкатегория, отдельно не повторяется. */
export function describeItemCategories(categories: readonly StudyMenuCategory[], categoryIds: readonly number[]) {
  const selected = categories.filter((category) => categoryIds.includes(category.id));
  const coveredParents = new Set(selected.map((category) => category.parentId).filter((parentId) => parentId !== null));

  return selected
    .filter((category) => !coveredParents.has(category.id))
    .map((category) => formatCategoryPath(categories, category.id))
    .join(", ");
}

/** Полное фото для окна позиции. */
export const FULL_IMAGE_SIDE = 1000;

/** Превью для карточки: она шириной около 250 px, на экранах с двойной плотностью нужно вдвое больше. */
export const THUMBNAIL_IMAGE_SIDE = 480;

const IMAGE_QUALITY = 0.85;

/** Уменьшает фото так, чтобы большая сторона не превышала maxSide, и перекодирует в WebP прямо в браузере. */
export async function shrinkImage(file: Blob, maxSide: number): Promise<Blob> {
  const bitmap = await createImageBitmap(file);
  const scale = Math.min(1, maxSide / Math.max(bitmap.width, bitmap.height));
  const width = Math.round(bitmap.width * scale);
  const height = Math.round(bitmap.height * scale);

  const canvas = document.createElement("canvas");
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext("2d");
  if (!context) throw new Error("Браузер не умеет обрабатывать фото.");

  context.drawImage(bitmap, 0, 0, width, height);
  bitmap.close();

  const webp = await canvasToBlob(canvas, "image/webp");
  // Safari не кодирует WebP и молча отдаёт PNG, который в разы тяжелее: тогда берём JPEG.
  const blob = webp?.type === "image/webp" ? webp : await canvasToBlob(canvas, "image/jpeg");
  if (!blob) throw new Error("Не удалось обработать фото.");
  return blob;
}

function canvasToBlob(canvas: HTMLCanvasElement, type: string) {
  return new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, type, IMAGE_QUALITY));
}

/** Переставляет элемент на соседнюю позицию; за край списка не уходит. */
export function moveById<T extends { id: number }>(list: readonly T[], id: number, offset: -1 | 1): T[] {
  const index = list.findIndex((entry) => entry.id === id);
  const target = index + offset;
  if (index < 0 || target < 0 || target >= list.length) return [...list];

  const next = [...list];
  [next[index], next[target]] = [next[target], next[index]];
  return next;
}
