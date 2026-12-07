export type StudyMenuCategory = {
  id: number;
  parentId: number | null;
  title: string;
};

export type StudyMenuCharacteristic = {
  title: string;
  value: string;
};

export type StudyMenuItem = {
  id: number;
  title: string;
  composition: string;
  mark: string;
  characteristics: StudyMenuCharacteristic[];
  categoryIds: number[];
  isHidden: boolean;
  imageVersion: string | null;
  /** Есть уменьшенная копия фото для карточки. Без неё карточка берёт полное фото. */
  hasThumbnail: boolean;
};

export type StudyMenu = {
  categories: StudyMenuCategory[];
  items: StudyMenuItem[];
};

export type StudyMenuItemForm = {
  title: string;
  composition: string;
  mark: string;
  characteristics: StudyMenuCharacteristic[];
  categoryIds: number[];
  isHidden: boolean;
};

export type StudyMenuImportResult = {
  categoriesAdded: number;
  itemsAdded: number;
  itemsSkipped: number;
  imagesFailed: number;
  thumbnailsAdded: number;
};

/** Кусок текста состава: обычный, **жирный** или ==выделенный==. */
export type CompositionSegment = {
  text: string;
  style: "plain" | "bold" | "accent";
};
