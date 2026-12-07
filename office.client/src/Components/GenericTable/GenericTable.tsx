import React, { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import ArrowDownwardRoundedIcon from "@mui/icons-material/ArrowDownwardRounded";
import ArrowUpwardRoundedIcon from "@mui/icons-material/ArrowUpwardRounded";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import CloseRoundedIcon from "@mui/icons-material/CloseRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import FileDownloadRoundedIcon from "@mui/icons-material/FileDownloadRounded";
import FilterListRoundedIcon from "@mui/icons-material/FilterListRounded";
import SaveRoundedIcon from "@mui/icons-material/SaveRounded";
import SearchRoundedIcon from "@mui/icons-material/SearchRounded";
import SettingsRoundedIcon from "@mui/icons-material/SettingsRounded";
import { createPortal } from "react-dom";
import { useLocation, useNavigate } from "react-router-dom";
import type { Cell, Feature, SheetData } from "write-excel-file/browser";
import useWindowSize from "../../Hooks/useWindowSize";
import Checkbox from "../Checkbox/Checkbox";
import Button from "../Button/Button";
import LoadingSpinner from "../LoadingSpinner/LoadingSpinner";
import { getReactNodeText, highlightMatches, highlightNode, includesNormalized, matchesSearch, normalizeSearchText } from "./searchUtils";
import { toExcelDate } from "../../Services/excelDate";
import { fetchTablePresets, saveTablePresets } from "./tablePresets.api";
import styles from "./GenericTable.module.css";

export interface WithId {
  id: string | number;
}

type ViewportBucket = "phone" | "tablet" | "desktop";

interface ResponsiveColumnOptions {
  defaultVisible?: boolean;
  responsivePriority?: number;
  responsivePriorityByViewport?: Partial<Record<ViewportBucket, number>>;
}

type BaseColumn<T> = ResponsiveColumnOptions & {
  label: string;
  sortValue?: (row: T) => string | number;
  filterValue?: (row: T) => string | number | null | undefined;
};

export type Column<T> =
  | (BaseColumn<T> & {
      key: keyof T;
    })
  | (BaseColumn<T> & {
      render: (row: T) => React.ReactNode;
    });

interface GenericTableProps<T extends WithId> {
  columns: Column<T>[];
  data: T[];
  routeTo?: string;
  onRowClick?: (row: T) => void;
  loading: boolean;
  addOption: boolean;
  onAddClick?: () => void;
  wrapperClassName?: string;
  initialVisibleRows?: number;
  rowsPerBatch?: number;
  tableStateKey?: string;
  /** Запрос, по которому отбираются строки (по видимым колонкам) и подсвечиваются совпадения. */
  searchQuery?: string;
  searchText?: string;
  onSearchTextChange?: (value: string) => void;
  searchPlaceholder?: string;
  exportFileName?: string;
}

type RowDensity = "compact" | "normal" | "comfortable";

interface PersistedTableState {
  sortColumnId: string | null;
  sortOrder: "asc" | "desc";
  orderedColumnIds?: string[];
  visibleColumnIds?: string[];
  visibleColumnMode?: "default" | "custom";
  rowDensity?: RowDensity;
  filters: Record<string, string[]>;
}

interface TablePresetState {
  sortColumnId: string | null;
  sortOrder: "asc" | "desc";
  orderedColumnIds: string[];
  visibleColumnIds: string[];
  visibleColumnMode: "default" | "custom";
  rowDensity: RowDensity;
}

interface TablePreset {
  id: string;
  name: string;
  state: TablePresetState;
}

interface PersistedTablePresets {
  activePresetId: string | null;
  presets: TablePreset[];
}

interface TablePresetStore extends PersistedTablePresets {
  storageKey: string;
  /** Изменён пользователем и ещё не отправлен на сервер. */
  dirty: boolean;
}

function emptyPresetStore(storageKey: string): TablePresetStore {
  return { storageKey, activePresetId: null, presets: [], dirty: false };
}

interface PopupPosition {
  left: number;
  top: number;
  maxHeight: number;
}

const EMPTY_FILTER_VALUE = "__generic_table_empty__";
const DEFAULT_ROW_DENSITY: RowDensity = "normal";
const PHONE_MAX_WIDTH = 586;
const TABLET_MAX_WIDTH = 900;
const PHONE_DEFAULT_VISIBLE_COLUMNS = 2;
const TABLET_DEFAULT_VISIBLE_COLUMNS = 4;
const ROW_DENSITY_OPTIONS: Array<{ value: RowDensity; label: string }> = [
  { value: "compact", label: "Компактно" },
  { value: "normal", label: "Обычно" },
  { value: "comfortable", label: "Увеличено" },
];

const RUSSIAN_COLLATOR = new Intl.Collator("ru", {
  sensitivity: "base",
  numeric: true,
});

function isKeyColumn<T>(column: Column<T>): column is Extract<Column<T>, { key: keyof T }> {
  return "key" in column;
}

function readPersistedState(storageKey: string): PersistedTableState | null {
  try {
    const raw = localStorage.getItem(storageKey);
    if (!raw) return null;

    const parsed = JSON.parse(raw) as Partial<PersistedTableState>;
    return {
      sortColumnId: typeof parsed.sortColumnId === "string" ? parsed.sortColumnId : null,
      sortOrder: parsed.sortOrder === "desc" ? "desc" : "asc",
      orderedColumnIds: Array.isArray(parsed.orderedColumnIds) ? parsed.orderedColumnIds : undefined,
      visibleColumnIds: Array.isArray(parsed.visibleColumnIds) ? parsed.visibleColumnIds : undefined,
      visibleColumnMode: parsed.visibleColumnMode === "custom" ? "custom" : "default",
      rowDensity:
        parsed.rowDensity === "compact" || parsed.rowDensity === "comfortable" || parsed.rowDensity === "normal"
          ? parsed.rowDensity
          : DEFAULT_ROW_DENSITY,
      filters: parsed.filters && typeof parsed.filters === "object" ? parsed.filters : {},
    };
  } catch {
    return null;
  }
}

function isRowDensity(value: unknown): value is RowDensity {
  return value === "compact" || value === "normal" || value === "comfortable";
}

function parseTablePresets(value: unknown): PersistedTablePresets {
  try {
    if (!value || typeof value !== "object") return { activePresetId: null, presets: [] };

    const parsed = value as Partial<PersistedTablePresets>;
    const presets = Array.isArray(parsed.presets)
      ? parsed.presets.flatMap((candidate): TablePreset[] => {
          if (!candidate || typeof candidate !== "object") return [];

          const preset = candidate as Partial<TablePreset>;
          const state = preset.state as Partial<TablePresetState> | undefined;
          if (
            typeof preset.id !== "string" ||
            typeof preset.name !== "string" ||
            !state ||
            !Array.isArray(state.orderedColumnIds) ||
            !Array.isArray(state.visibleColumnIds) ||
            !isRowDensity(state.rowDensity)
          ) {
            return [];
          }

          return [{
            id: preset.id,
            name: preset.name,
            state: {
              sortColumnId: typeof state.sortColumnId === "string" ? state.sortColumnId : null,
              sortOrder: state.sortOrder === "desc" ? "desc" : "asc",
              orderedColumnIds: state.orderedColumnIds.filter((id): id is string => typeof id === "string"),
              visibleColumnIds: state.visibleColumnIds.filter((id): id is string => typeof id === "string"),
              visibleColumnMode: state.visibleColumnMode === "default" ? "default" : "custom",
              rowDensity: state.rowDensity,
            },
          }];
        })
      : [];
    const activePresetId =
      typeof parsed.activePresetId === "string" && presets.some(({ id }) => id === parsed.activePresetId)
        ? parsed.activePresetId
        : null;

    return { activePresetId, presets };
  } catch {
    return { activePresetId: null, presets: [] };
  }
}

// Раньше пресеты жили только в браузере: такие при первой загрузке переносятся на сервер.
function readLocalTablePresets(storageKey: string): PersistedTablePresets {
  try {
    const raw = localStorage.getItem(storageKey);
    return parseTablePresets(raw ? JSON.parse(raw) : null);
  } catch {
    return { activePresetId: null, presets: [] };
  }
}

function createPresetId(): string {
  return `preset-${Date.now()}-${Math.random().toString(36).slice(2, 9)}`;
}

function normalizeExportValue(value: unknown): string | number | boolean | Date {
  if (value instanceof Date && !Number.isNaN(value.getTime())) return value;
  if (typeof value === "number" && Number.isFinite(value)) return value;
  if (typeof value === "boolean") return value;
  if (typeof value === "string") return value;
  if (Array.isArray(value)) return value.map((item) => String(item ?? "")).join(", ");
  if (value === null || value === undefined) return "";
  return String(value);
}

function sanitizeExportFileName(value: string): string {
  const sanitized = value
    .trim()
    .replace(/[<>:"/\\|?*\u0000-\u001F]/g, "_")
    .replace(/\s+/g, " ");
  return sanitized || "table";
}

function normalizeFilterValue(value: string | number | null | undefined): string {
  if (value === null || value === undefined || value === "") return EMPTY_FILTER_VALUE;
  return String(value);
}

function displayFilterValue(value: string): string {
  return value === EMPTY_FILTER_VALUE ? "(Пустые)" : value;
}

function hasColumnFilter(filters: Record<string, string[]>, columnId: string): boolean {
  return Object.prototype.hasOwnProperty.call(filters, columnId);
}

function areStringArraysEqual(a: string[], b: string[]): boolean {
  if (a.length !== b.length) return false;
  return a.every((value, index) => value === b[index]);
}

/** Возвращает прежний массив, пока его содержимое не изменилось. */
function useStableIds(ids: string[]): string[] {
  const [stableIds, setStableIds] = useState(ids);
  if (areStringArraysEqual(stableIds, ids)) return stableIds;
  setStableIds(ids);
  return ids;
}

function getDefaultVisibleColumnLimit(viewportWidth: number): number | null {
  if (viewportWidth <= PHONE_MAX_WIDTH) return PHONE_DEFAULT_VISIBLE_COLUMNS;
  if (viewportWidth <= TABLET_MAX_WIDTH) return TABLET_DEFAULT_VISIBLE_COLUMNS;
  return null;
}

function getViewportBucket(viewportWidth: number): ViewportBucket {
  if (viewportWidth <= PHONE_MAX_WIDTH) return "phone";
  if (viewportWidth <= TABLET_MAX_WIDTH) return "tablet";
  return "desktop";
}

function getColumnResponsivePriority<T>(column: Column<T>, viewportBucket: ViewportBucket, index: number): number {
  const viewportPriority = column.responsivePriorityByViewport?.[viewportBucket];
  if (typeof viewportPriority === "number") return viewportPriority;
  if (typeof column.responsivePriority === "number") return column.responsivePriority;
  if (viewportBucket !== "desktop") return 10_000 + index;
  return index;
}

export function computePopupPosition(
  anchorRect: DOMRect,
  popupWidth: number,
  popupHeight: number,
  viewportWidth: number,
  viewportHeight: number,
  preferAbove = false,
): PopupPosition {
  const margin = 8;
  const gap = 8;
  const preferredRightSpace = viewportWidth - anchorRect.left - margin;
  const preferredLeftSpace = anchorRect.right - margin;

  let left =
    preferredRightSpace >= popupWidth || preferredRightSpace >= preferredLeftSpace
      ? anchorRect.left
      : anchorRect.right - popupWidth;
  left = Math.max(margin, Math.min(left, viewportWidth - popupWidth - margin));

  const availableBelow = Math.max(0, viewportHeight - anchorRect.bottom - gap - margin);
  const availableAbove = Math.max(0, anchorRect.top - gap - margin);
  const minimumUsableHeight = Math.min(180, popupHeight);

  // Вверх открываем, только если меню помещается целиком или сверху места не меньше, чем снизу:
  // у короткой таблицы кнопка стоит высоко, и меню сверху обрезалось бы.
  const shouldOpenBelow = preferAbove
    ? availableAbove < popupHeight && availableBelow > availableAbove
    :availableBelow >= minimumUsableHeight || availableBelow >= availableAbove;

  const availableHeight = shouldOpenBelow ? availableBelow : availableAbove;
  const renderedHeight = Math.min(popupHeight, availableHeight);
  const top = shouldOpenBelow
    ? anchorRect.bottom + gap
    : Math.max(margin, anchorRect.top - gap - renderedHeight);

  return {
    left,
    top,
    maxHeight: availableHeight,
  };
}

function GenericTable<T extends WithId>({
  columns,
  data,
  routeTo,
  onRowClick,
  loading,
  addOption,
  onAddClick,
  wrapperClassName,
  initialVisibleRows = 20,
  rowsPerBatch = 10,
  tableStateKey,
  searchQuery = "",
  searchText,
  onSearchTextChange,
  searchPlaceholder = "Поиск...",
  exportFileName,
}: GenericTableProps<T>) {
  const navigate = useNavigate();
  const location = useLocation();
  const tbodyRef = useRef<HTMLTableSectionElement | null>(null);
  const wrapperRef = useRef<HTMLDivElement | null>(null);
  const searchInputRef = useRef<HTMLInputElement | null>(null);
  const filterMenuRef = useRef<HTMLDivElement | null>(null);
  const settingsMenuRef = useRef<HTMLDivElement | null>(null);
  const filterButtonRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  const filterSearchRef = useRef<Record<string, string>>({});
  const settingsButtonRef = useRef<HTMLButtonElement | null>(null);
  const { width: viewportWidth } = useWindowSize();
  const viewportBucket = getViewportBucket(viewportWidth);
  const persistedStateKey = `genericTable:${tableStateKey ?? location.pathname}:${viewportBucket}`;
  const presetsStorageKey = `${persistedStateKey}:presets`;
  const persistedState = useMemo(() => readPersistedState(persistedStateKey), [persistedStateKey]);
  const [presetStore, setPresetStore] = useState<TablePresetStore>(() => emptyPresetStore(presetsStorageKey));
  const presetSaveQueueRef = useRef<Promise<void>>(Promise.resolve());

  const columnsWithId = useMemo(
    () =>
      columns.map((column, index) => ({
        id: isKeyColumn(column) ? String(column.key) : `${column.label}_${index}`,
        column,
      })),
    [columns],
  );
  const columnsById = useMemo(
    () => Object.fromEntries(columnsWithId.map((entry) => [entry.id, entry])) as Record<string, (typeof columnsWithId)[number]>,
    [columnsWithId],
  );
  // Страница может пересоздавать колонки на каждый рендер, например при вводе в поиск.
  // Пока состав прежний, списки должны остаться теми же, иначе сбросятся сортировка и фильтры.
  const defaultOrderedColumnIds = useStableIds(columnsWithId.map(({ id }) => id));
  const baseDefaultVisibleColumnIds = useStableIds(
    columnsWithId
      .filter(({ column }) => column.defaultVisible !== false)
      .map(({ id }) => id),
  );
  const defaultVisibleColumnIds = useMemo(() => {
    const limit = getDefaultVisibleColumnLimit(viewportWidth);
    if (limit === null || baseDefaultVisibleColumnIds.length <= limit) {
      return baseDefaultVisibleColumnIds;
    }

    const visibleColumnSet = new Set(baseDefaultVisibleColumnIds);
    const prioritizedIds = columnsWithId
      .map((entry, index) => ({
        id: entry.id,
        priority: getColumnResponsivePriority(entry.column, viewportBucket, index),
        index,
      }))
      .filter(({ id }) => visibleColumnSet.has(id))
      .sort((a, b) => (a.priority === b.priority ? a.index - b.index : a.priority - b.priority))
      .slice(0, Math.max(1, limit))
      .map(({ id }) => id);

    const prioritizedIdSet = new Set(prioritizedIds);
    return baseDefaultVisibleColumnIds.filter((id) => prioritizedIdSet.has(id));
  }, [baseDefaultVisibleColumnIds, columnsWithId, viewportBucket, viewportWidth]);

  const deriveOrderedColumnIds = (persistedOrderedColumnIds?: string[]) => {
    if (!persistedOrderedColumnIds || persistedOrderedColumnIds.length === 0) {
      return defaultOrderedColumnIds;
    }

    const existing = persistedOrderedColumnIds.filter((id) => defaultOrderedColumnIds.includes(id));
    const missing = defaultOrderedColumnIds.filter((id) => !existing.includes(id));
    return [...existing, ...missing];
  };

  const deriveVisibleColumnIds = (persistedVisibleColumnIds?: string[]) => {
    const fallback = defaultVisibleColumnIds.length > 0 ? defaultVisibleColumnIds : defaultOrderedColumnIds.slice(0, 1);

    if (!persistedVisibleColumnIds || persistedVisibleColumnIds.length === 0) {
      return fallback;
    }

    const persistedExisting = persistedVisibleColumnIds.filter((id) => defaultOrderedColumnIds.includes(id));
    return persistedExisting.length > 0 ? persistedExisting : fallback;
  };

  const initialVisibleColumnMode: "default" | "custom" = (() => {
    if (persistedState?.visibleColumnMode === "default" || persistedState?.visibleColumnMode === "custom") {
      return persistedState.visibleColumnMode;
    }

    const persistedVisibleColumnIds = persistedState?.visibleColumnIds?.filter((id) => defaultOrderedColumnIds.includes(id)) ?? [];
    if (persistedVisibleColumnIds.length === 0) {
      return "default";
    }

    return areStringArraysEqual(persistedVisibleColumnIds, baseDefaultVisibleColumnIds) ? "default" : "custom";
  })();

  const [sortColumnId, setSortColumnId] = useState<string | null>(persistedState?.sortColumnId ?? null);
  const [sortOrder, setSortOrder] = useState<"asc" | "desc">(persistedState?.sortOrder ?? "asc");
  const [orderedColumnIds, setOrderedColumnIds] = useState<string[]>(() =>
    deriveOrderedColumnIds(persistedState?.orderedColumnIds),
  );
  const [visibleColumnMode, setVisibleColumnMode] = useState<"default" | "custom">(initialVisibleColumnMode);
  const [visibleColumnIds, setVisibleColumnIds] = useState<string[]>(() =>
    deriveVisibleColumnIds(initialVisibleColumnMode === "custom" ? persistedState?.visibleColumnIds : undefined),
  );
  const [rowDensity, setRowDensity] = useState<RowDensity>(persistedState?.rowDensity ?? DEFAULT_ROW_DENSITY);
  const [visibleRowsCount, setVisibleRowsCount] = useState(initialVisibleRows);
  const [filters, setFilters] = useState<Record<string, string[]>>(persistedState?.filters ?? {});
  const [openFilterColumnId, setOpenFilterColumnId] = useState<string | null>(null);
  const [filterSearchText, setFilterSearchText] = useState("");
  const [filterMenuPosition, setFilterMenuPosition] = useState<PopupPosition | null>(null);
  const [columnsMenuOpen, setColumnsMenuOpen] = useState(false);
  const [columnsMenuPosition, setColumnsMenuPosition] = useState<PopupPosition | null>(null);
  const [isPresetEditorOpen, setIsPresetEditorOpen] = useState(false);
  const [newPresetName, setNewPresetName] = useState("");
  const [isExporting, setIsExporting] = useState(false);

  useEffect(() => {
    let cancelled = false;
    setPresetStore(emptyPresetStore(presetsStorageKey));
    setIsPresetEditorOpen(false);
    setNewPresetName("");

    const load = async () => {
      const local = readLocalTablePresets(presetsStorageKey);
      let loaded = local;
      let migrate = false;
      try {
        const server = await fetchTablePresets(presetsStorageKey);
        if (server === null) migrate = local.presets.length > 0;
        else loaded = parseTablePresets(server);
      } catch {
        // сервер недоступен: показываем то, что осталось в браузере
      }
      if (cancelled) return;
      // пока шла загрузка, пользователь мог уже поменять пресеты: его правка важнее
      setPresetStore((current) =>
        current.storageKey !== presetsStorageKey || current.dirty
          ? current
          : { storageKey: presetsStorageKey, ...loaded, dirty: migrate },
      );
    };
    void load();

    return () => {
      cancelled = true;
    };
  }, [presetsStorageKey]);

  useEffect(() => {
    if (!presetStore.dirty || presetStore.storageKey !== presetsStorageKey) return;

    const key = presetsStorageKey;
    const payload: PersistedTablePresets = {
      activePresetId: presetStore.activePresetId,
      presets: presetStore.presets,
    };
    // сохранения идут по очереди, чтобы старое не перезаписало новое
    presetSaveQueueRef.current = presetSaveQueueRef.current.then(async () => {
      try {
        await saveTablePresets(key, payload);
        localStorage.removeItem(key);
      } catch {
        // пресеты остаются в памяти и уйдут на сервер со следующим изменением
      }
    });
    setPresetStore((current) => (current === presetStore ? { ...current, dirty: false } : current));
  }, [presetStore, presetsStorageKey]);

  useEffect(() => {
    const nextVisibleColumnMode: "default" | "custom" = (() => {
      if (persistedState?.visibleColumnMode === "default" || persistedState?.visibleColumnMode === "custom") {
        return persistedState.visibleColumnMode;
      }

      const persistedVisibleColumnIds =
        persistedState?.visibleColumnIds?.filter((id) => defaultOrderedColumnIds.includes(id)) ?? [];
      if (persistedVisibleColumnIds.length === 0) {
        return "default";
      }

      return areStringArraysEqual(persistedVisibleColumnIds, baseDefaultVisibleColumnIds) ? "default" : "custom";
    })();

    const nextVisibleColumnIds = deriveVisibleColumnIds(
      nextVisibleColumnMode === "custom" ? persistedState?.visibleColumnIds : undefined,
    );

    setSortColumnId(persistedState?.sortColumnId ?? nextVisibleColumnIds[0] ?? defaultOrderedColumnIds[0] ?? null);
    setSortOrder(persistedState?.sortOrder ?? "asc");
    setOrderedColumnIds(deriveOrderedColumnIds(persistedState?.orderedColumnIds));
    setVisibleColumnMode(nextVisibleColumnMode);
    setVisibleColumnIds(nextVisibleColumnIds);
    setRowDensity(persistedState?.rowDensity ?? DEFAULT_ROW_DENSITY);
    setFilters(persistedState?.filters ?? {});
    setOpenFilterColumnId(null);
    setFilterSearchText("");
    setColumnsMenuOpen(false);
    setColumnsMenuPosition(null);
    filterSearchRef.current = {};
  }, [baseDefaultVisibleColumnIds, defaultOrderedColumnIds, persistedState, persistedStateKey]);

  useEffect(() => {
    setOrderedColumnIds((current) => {
      const next = deriveOrderedColumnIds(current);
      return areStringArraysEqual(current, next) ? current : next;
    });
  }, [defaultOrderedColumnIds]);

  useEffect(() => {
    setVisibleColumnIds((current) => {
      const next = visibleColumnMode === "default" ? deriveVisibleColumnIds() : deriveVisibleColumnIds(current);
      return areStringArraysEqual(current, next) ? current : next;
    });
  }, [defaultOrderedColumnIds, defaultVisibleColumnIds, visibleColumnMode]);

  useEffect(() => {
    if (columnsWithId.length === 0) {
      setSortColumnId(null);
      return;
    }

    if (!columnsWithId.some(({ id }) => id === sortColumnId)) {
      setSortColumnId(deriveVisibleColumnIds()[0] ?? columnsWithId[0].id);
      setSortOrder("asc");
    }
  }, [columnsWithId, sortColumnId]);

  const visibleColumns = useMemo(() => {
    const visibleSet = new Set(visibleColumnIds);
    return orderedColumnIds
      .map((id) => columnsById[id])
      .filter((entry): entry is NonNullable<typeof entry> => Boolean(entry) && visibleSet.has(entry.id));
  }, [columnsById, orderedColumnIds, visibleColumnIds]);

  useEffect(() => {
    if (visibleColumns.length === 0) {
      setVisibleColumnIds(defaultVisibleColumnIds.length > 0 ? defaultVisibleColumnIds : columnsWithId.slice(0, 1).map(({ id }) => id));
      return;
    }

    if (!visibleColumns.some(({ id }) => id === sortColumnId)) {
      setSortColumnId(visibleColumns[0].id);
      setSortOrder("asc");
    }
  }, [columnsWithId, defaultVisibleColumnIds, sortColumnId, visibleColumns]);

  useEffect(() => {
    const onPointerDown = (event: MouseEvent) => {
      const targetNode = event.target as Node;

      if (openFilterColumnId) {
        if (filterMenuRef.current?.contains(targetNode)) return;
        if (filterButtonRefs.current[openFilterColumnId]?.contains(targetNode)) return;
        setOpenFilterColumnId(null);
      }

      if (columnsMenuOpen) {
        if (settingsMenuRef.current?.contains(targetNode)) return;
        if (settingsButtonRef.current?.contains(targetNode)) return;
        setColumnsMenuOpen(false);
      }
    };

    document.addEventListener("mousedown", onPointerDown);
    return () => document.removeEventListener("mousedown", onPointerDown);
  }, [columnsMenuOpen, openFilterColumnId]);

  useEffect(() => {
    const searchText = openFilterColumnId ? filterSearchRef.current[openFilterColumnId] ?? "" : "";
    setFilterSearchText(searchText);
  }, [openFilterColumnId]);

  useEffect(() => {
    if (!openFilterColumnId) {
      setFilterMenuPosition(null);
      return;
    }

    const updateFilterMenuPosition = () => {
      const button = filterButtonRefs.current[openFilterColumnId];
      if (!button) return;

      const popupPosition = computePopupPosition(
        button.getBoundingClientRect(),
        filterMenuRef.current?.offsetWidth ?? 280,
        filterMenuRef.current?.offsetHeight ?? 360,
        window.innerWidth,
        window.innerHeight,
      );

      setFilterMenuPosition(popupPosition);
    };

    updateFilterMenuPosition();
    window.addEventListener("resize", updateFilterMenuPosition);
    const handleFilterMenuScroll = (event: Event) => {
      const targetNode = event.target as Node | null;
      if (targetNode && filterMenuRef.current?.contains(targetNode)) return;
      updateFilterMenuPosition();
    };
    window.addEventListener("scroll", handleFilterMenuScroll, true);

    return () => {
      window.removeEventListener("resize", updateFilterMenuPosition);
      window.removeEventListener("scroll", handleFilterMenuScroll, true);
    };
  }, [openFilterColumnId, visibleColumnIds]);

  useLayoutEffect(() => {
    if (!columnsMenuOpen) {
      setColumnsMenuPosition(null);
      return;
    }

    const updateColumnsMenuPosition = () => {
      const button = settingsButtonRef.current;
      if (!button) return;
      const estimatedColumnsMenuHeight = columnsWithId.length > 1
        ? 250 + Math.min(columnsWithId.length * 38, 250) + (isPresetEditorOpen ? 50 : 0)
        : 220 + (isPresetEditorOpen ? 50 : 0);

      const popupPosition = computePopupPosition(
        button.getBoundingClientRect(),
        settingsMenuRef.current?.offsetWidth ?? 280,
        settingsMenuRef.current?.offsetHeight ?? estimatedColumnsMenuHeight,
        window.innerWidth,
        window.innerHeight,
        true,
      );

      setColumnsMenuPosition(popupPosition);
    };

    updateColumnsMenuPosition();
    window.addEventListener("resize", updateColumnsMenuPosition);
    const handleColumnsMenuScroll = (event: Event) => {
      const targetNode = event.target as Node | null;
      if (targetNode && settingsMenuRef.current?.contains(targetNode)) return;
      updateColumnsMenuPosition();
    };
    window.addEventListener("scroll", handleColumnsMenuScroll, true);

    return () => {
      window.removeEventListener("resize", updateColumnsMenuPosition);
      window.removeEventListener("scroll", handleColumnsMenuScroll, true);
    };
  }, [columnsMenuOpen, columnsWithId.length, isPresetEditorOpen, presetStore.presets.length]);

  useLayoutEffect(() => {
    const menu = settingsMenuRef.current;
    const button = settingsButtonRef.current;
    if (!columnsMenuOpen || !columnsMenuPosition || !menu || !button || menu.offsetHeight <= 0) return;

    const measuredPosition = computePopupPosition(
      button.getBoundingClientRect(),
      menu.offsetWidth || 280,
      menu.offsetHeight,
      window.innerWidth,
      window.innerHeight,
      true,
    );

    if (
      measuredPosition.left !== columnsMenuPosition.left ||
      measuredPosition.top !== columnsMenuPosition.top ||
      measuredPosition.maxHeight !== columnsMenuPosition.maxHeight
    ) {
      setColumnsMenuPosition(measuredPosition);
    }
  }, [columnsMenuOpen, columnsMenuPosition]);

  const getCellValue = (row: T, column: Column<T>): React.ReactNode => {
    if (isKeyColumn(column)) return String(row[column.key] ?? "");
    return column.render(row);
  };

  const getSortValue = (row: T, column: Column<T>): string | number => {
    if (column.sortValue) return column.sortValue(row);

    if (isKeyColumn(column)) {
      const value = row[column.key];
      if (Array.isArray(value)) return value.length;
      if (typeof value === "number") return value;
      return String(value ?? "");
    }

    return "";
  };

  const getFilterValue = (row: T, column: Column<T>): string => {
    if (column.filterValue) return normalizeFilterValue(column.filterValue(row));

    if (isKeyColumn(column)) {
      return normalizeFilterValue(row[column.key] as string | number | null | undefined);
    }

    const rendered = column.render(row);
    if (typeof rendered === "string" || typeof rendered === "number") {
      return normalizeFilterValue(rendered);
    }

    if (column.sortValue) return normalizeFilterValue(column.sortValue(row));
    return EMPTY_FILTER_VALUE;
  };

  const getCellText = (row: T, column: Column<T>): string => {
    const text = getReactNodeText(getCellValue(row, column)).trim();
    if (text || isKeyColumn(column) || !column.filterValue) return text;
    return String(column.filterValue(row) ?? "");
  };

  const searchedData = useMemo(() => {
    if (!normalizeSearchText(searchQuery)) return data;
    return data.filter((row) =>
      matchesSearch(visibleColumns.map(({ column }) => getCellText(row, column)), searchQuery),
    );
  }, [data, searchQuery, visibleColumns]);

  const filteredData = useMemo(() => {
    const activeFilters = Object.entries(filters).filter(([columnId]) => visibleColumns.some(({ id }) => id === columnId));
    if (activeFilters.length === 0) return searchedData;

    return searchedData.filter((row) =>
      activeFilters.every(([columnId, selectedValues]) => {
        const columnEntry = columnsWithId.find(({ id }) => id === columnId);
        if (!columnEntry) return true;
        return selectedValues.includes(getFilterValue(row, columnEntry.column));
      }),
    );
  }, [columnsWithId, filters, searchedData, visibleColumns]);

  const filterOptionStatsByColumn = useMemo(() => {
    const stats = Object.fromEntries(
      visibleColumns.map(({ id }) => [id, {} as Record<string, number>]),
    ) as Record<string, Record<string, number>>;

    visibleColumns.forEach(({ id, column }) => {
      const dataWithoutCurrentFilter = searchedData.filter((row) =>
        Object.entries(filters).every(([filterColumnId, selectedValues]) => {
          if (filterColumnId === id) return true;
          const columnEntry = columnsWithId.find(({ id: candidateId }) => candidateId === filterColumnId);
          if (!columnEntry) return true;
          return selectedValues.includes(getFilterValue(row, columnEntry.column));
        }),
      );

      dataWithoutCurrentFilter.forEach((row) => {
        const value = getFilterValue(row, column);
        stats[id][value] = (stats[id][value] ?? 0) + 1;
      });
    });

    return stats;
  }, [columnsWithId, filters, searchedData, visibleColumns]);

  const filterOptionsByColumn = useMemo(() => {
    const entries = visibleColumns.map(({ id }) => {
      const values = Object.keys(filterOptionStatsByColumn[id] ?? {}).sort((a, b) =>
        displayFilterValue(a).localeCompare(displayFilterValue(b), "ru"),
      );

      return [id, values] as const;
    });

    return Object.fromEntries(entries) as Record<string, string[]>;
  }, [filterOptionStatsByColumn, visibleColumns]);

  // Все значения столбца, включая скрытые общим поиском и фильтрами соседних столбцов: выбор делается
  // среди них, чтобы после снятия этих ограничений вернулись и остальные подходящие строки.
  const allValuesByColumn = useMemo(
    () =>
      Object.fromEntries(
        visibleColumns.map(({ id, column }) => [
          id,
          Array.from(new Set(data.map((row) => getFilterValue(row, column)))),
        ]),
      ) as Record<string, string[]>,
    [data, visibleColumns],
  );

  const sortedData = useMemo(() => {
    if (loading) return filteredData;

    const columnEntry = visibleColumns.find(({ id }) => id === sortColumnId) ?? visibleColumns[0];
    if (!columnEntry) return filteredData;

    return [...filteredData].sort((a, b) => {
      const av = getSortValue(a, columnEntry.column);
      const bv = getSortValue(b, columnEntry.column);

      if (typeof av === "number" && typeof bv === "number") {
        return sortOrder === "asc" ? av - bv : bv - av;
      }

      const comparison = RUSSIAN_COLLATOR.compare(String(av), String(bv));
      return sortOrder === "asc" ? comparison : -comparison;
    });
  }, [filteredData, loading, sortColumnId, sortOrder, visibleColumns]);

  useEffect(() => {
    const visibleColumnSet = new Set(visibleColumnIds);
    setFilters((current) => {
      const next = Object.fromEntries(
        Object.entries(current).filter(([columnId]) => visibleColumnSet.has(columnId)),
      );
      return Object.keys(next).length === Object.keys(current).length ? current : next;
    });
  }, [visibleColumnIds]);

  useEffect(() => {
    const payload: PersistedTableState = {
      sortColumnId,
      sortOrder,
      orderedColumnIds,
      visibleColumnIds,
      visibleColumnMode,
      rowDensity,
      filters,
    };

    localStorage.setItem(persistedStateKey, JSON.stringify(payload));
  }, [filters, orderedColumnIds, persistedStateKey, rowDensity, sortColumnId, sortOrder, visibleColumnIds, visibleColumnMode]);

  useEffect(() => {
    setVisibleRowsCount(initialVisibleRows);
    if (typeof tbodyRef.current?.scrollTo === "function") {
      tbodyRef.current.scrollTo({ top: 0 });
    } else if (tbodyRef.current) {
      tbodyRef.current.scrollTop = 0;
    }
  }, [filteredData, initialVisibleRows, loading, sortColumnId, sortOrder, visibleColumnIds]);

  useEffect(() => {
    if (loading) return;

    setVisibleRowsCount((current) => {
      if (current <= sortedData.length) return current;
      return Math.max(initialVisibleRows, sortedData.length);
    });
  }, [initialVisibleRows, loading, sortedData.length]);

  const visibleData = useMemo(
    () => sortedData.slice(0, visibleRowsCount),
    [sortedData, visibleRowsCount],
  );

  useEffect(() => {
    if (loading) return;

    const tbody = tbodyRef.current;
    if (!tbody) return;
    if (visibleRowsCount >= sortedData.length) return;

    if (tbody.scrollHeight <= tbody.clientHeight + 1) {
      setVisibleRowsCount((current) => Math.min(current + rowsPerBatch, sortedData.length));
    }
  }, [loading, rowsPerBatch, sortedData.length, visibleRowsCount]);

  const handleTableScroll = (event: React.UIEvent<HTMLTableSectionElement>) => {
    if (loading) return;

    const target = event.currentTarget;
    const distanceToBottom = target.scrollHeight - target.scrollTop - target.clientHeight;
    if (distanceToBottom > 120) return;

    setVisibleRowsCount((current) => {
      if (current >= sortedData.length) return current;
      return Math.min(current + rowsPerBatch, sortedData.length);
    });
  };

  const handleSort = (columnId: string) => {
    if (sortColumnId === columnId) {
      setSortOrder((prev) => (prev === "asc" ? "desc" : "asc"));
      return;
    }

    setSortColumnId(columnId);
    setSortOrder("asc");
  };

  const handleFilterButtonClick = (columnId: string) => {
    setOpenFilterColumnId((current) => (current === columnId ? null : columnId));
    setColumnsMenuOpen(false);
  };

  const getAllValues = (columnId: string): string[] => allValuesByColumn[columnId] ?? [];

  const getSelectedValues = (columnId: string): string[] =>
    hasColumnFilter(filters, columnId) ? filters[columnId] : getAllValues(columnId);

  const matchFilterValues = (values: string[], query: string): string[] =>
    values.filter((value) => includesNormalized(displayFilterValue(value), query));

  const setColumnSelection = (columnId: string, values: string[]) => {
    const selected = new Set(values);
    const isEverythingSelected = getAllValues(columnId).every((value) => selected.has(value));

    setFilters((current) => {
      if (isEverythingSelected) {
        const next = { ...current };
        delete next[columnId];
        return next;
      }

      return {
        ...current,
        [columnId]: values,
      };
    });
  };

  const handleToggleFilterValue = (columnId: string, value: string) => {
    const selectedValues = getSelectedValues(columnId);
    const nextValues = selectedValues.includes(value)
      ? selectedValues.filter((item) => item !== value)
      : [...selectedValues, value];

    setColumnSelection(columnId, nextValues);
  };

  const handleToggleSelectAll = (columnId: string, checked: boolean) => {
    setColumnSelection(columnId, checked ? matchFilterValues(getAllValues(columnId), filterSearchText) : []);
  };

  // Ввод сразу фильтрует таблицу: отмеченными остаются только подходящие значения.
  const handleFilterSearchChange = (columnId: string, value: string) => {
    filterSearchRef.current[columnId] = value;
    setFilterSearchText(value);
    if (normalizeSearchText(value) === normalizeSearchText(filterSearchText)) return;
    setColumnSelection(columnId, matchFilterValues(getAllValues(columnId), value));
  };

  const resetColumnFilter = (columnId: string) => {
    filterSearchRef.current[columnId] = "";
    setFilterSearchText("");
    setFilters((current) => {
      const next = { ...current };
      delete next[columnId];
      return next;
    });
  };

  const isColumnFiltered = (columnId: string) => {
    if (!hasColumnFilter(filters, columnId)) return false;
    const selected = new Set(filters[columnId]);
    return getAllValues(columnId).some((value) => !selected.has(value));
  };

  const handleToggleVisibleColumn = (columnId: string) => {
    setVisibleColumnMode("custom");
    setVisibleColumnIds((current) => {
      const isVisible = current.includes(columnId);

      if (isVisible) {
        if (current.length === 1) return current;
        return current.filter((id) => id !== columnId);
      }

      const nextVisibleSet = new Set([...current, columnId]);
      return columnsWithId.filter(({ id }) => nextVisibleSet.has(id)).map(({ id }) => id);
    });
  };

  const handleMoveColumn = (columnId: string, direction: "up" | "down") => {
    setOrderedColumnIds((current) => {
      const currentIndex = current.indexOf(columnId);
      if (currentIndex === -1) return current;

      const targetIndex = direction === "up" ? currentIndex - 1 : currentIndex + 1;
      if (targetIndex < 0 || targetIndex >= current.length) return current;

      const next = [...current];
      [next[currentIndex], next[targetIndex]] = [next[targetIndex], next[currentIndex]];
      return next;
    });
  };

  const activePreset = presetStore.presets.find(({ id }) => id === presetStore.activePresetId) ?? null;
  const normalizedNewPresetName = newPresetName.trim();
  const isPresetNameDuplicate = presetStore.presets.some(
    ({ name }) => name.localeCompare(normalizedNewPresetName, "ru", { sensitivity: "base" }) === 0,
  );

  const capturePresetState = (): TablePresetState => ({
    sortColumnId,
    sortOrder,
    orderedColumnIds: [...orderedColumnIds],
    visibleColumnIds: [...visibleColumnIds],
    visibleColumnMode,
    rowDensity,
  });

  const applyDefaultTableLayout = () => {
    const defaultVisible =
      defaultVisibleColumnIds.length > 0
        ? defaultVisibleColumnIds
        : defaultOrderedColumnIds.slice(0, 1);

    setSortColumnId(defaultVisible[0] ?? defaultOrderedColumnIds[0] ?? null);
    setSortOrder("asc");
    setOrderedColumnIds(defaultOrderedColumnIds);
    setVisibleColumnMode("default");
    setVisibleColumnIds(defaultVisible);
    setRowDensity(DEFAULT_ROW_DENSITY);
    setPresetStore((current) => (current.activePresetId === null ? current : { ...current, dirty: true, activePresetId: null }));
    setIsPresetEditorOpen(false);
    setNewPresetName("");
  };

  const applyPreset = (preset: TablePreset) => {
    const nextOrderedColumnIds = deriveOrderedColumnIds(preset.state.orderedColumnIds);
    const nextVisibleColumnIds =
      preset.state.visibleColumnMode === "default"
        ? deriveVisibleColumnIds()
        : deriveVisibleColumnIds(preset.state.visibleColumnIds);
    const nextSortColumnId =
      preset.state.sortColumnId && nextVisibleColumnIds.includes(preset.state.sortColumnId)
        ? preset.state.sortColumnId
        : nextVisibleColumnIds[0] ?? nextOrderedColumnIds[0] ?? null;

    setOrderedColumnIds(nextOrderedColumnIds);
    setVisibleColumnMode(preset.state.visibleColumnMode);
    setVisibleColumnIds(nextVisibleColumnIds);
    setRowDensity(preset.state.rowDensity);
    setSortColumnId(nextSortColumnId);
    setSortOrder(preset.state.sortOrder);
    setPresetStore((current) => ({ ...current, dirty: true, activePresetId: preset.id }));
    setIsPresetEditorOpen(false);
    setNewPresetName("");
  };

  const handlePresetSelection = (event: React.ChangeEvent<HTMLSelectElement>) => {
    const presetId = event.target.value;
    if (!presetId) {
      applyDefaultTableLayout();
      return;
    }

    const preset = presetStore.presets.find(({ id }) => id === presetId);
    if (preset) applyPreset(preset);
  };

  const handleCreatePreset = (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!normalizedNewPresetName || isPresetNameDuplicate) return;

    const preset: TablePreset = {
      id: createPresetId(),
      name: normalizedNewPresetName,
      state: capturePresetState(),
    };

    setPresetStore((current) => ({
      ...current,
      dirty: true,
      activePresetId: preset.id,
      presets: [...current.presets, preset],
    }));
    setNewPresetName("");
    setIsPresetEditorOpen(false);
  };

  const handleSaveActivePreset = () => {
    if (!activePreset) return;
    const nextState = capturePresetState();

    setPresetStore((current) => ({
      ...current,
      dirty: true,
      presets: current.presets.map((preset) =>
        preset.id === activePreset.id ? { ...preset, state: nextState } : preset,
      ),
    }));
  };

  const handleDeleteActivePreset = () => {
    if (!activePreset) return;

    setPresetStore((current) => ({
      ...current,
      dirty: true,
      activePresetId: null,
      presets: current.presets.filter(({ id }) => id !== activePreset.id),
    }));
  };

  const areColumnsCustomized = useMemo(
    () =>
      !areStringArraysEqual(
        visibleColumnIds,
        defaultVisibleColumnIds.length > 0 ? defaultVisibleColumnIds : defaultOrderedColumnIds.slice(0, 1),
      ) || !areStringArraysEqual(orderedColumnIds, defaultOrderedColumnIds) || rowDensity !== DEFAULT_ROW_DENSITY,
    [defaultOrderedColumnIds, defaultVisibleColumnIds, orderedColumnIds, rowDensity, visibleColumnIds],
  );

  const resetTableSettings = () => {
    applyDefaultTableLayout();
    setFilters({});
    filterSearchRef.current = {};
    setOpenFilterColumnId(null);
  };

  const onRowClickHandle = (row: T | null) => {
    if (row && onRowClick) {
      onRowClick(row);
      return;
    }

    if (!routeTo) return;

    if (!row) {
      navigate(routeTo);
      return;
    }

    navigate(`${routeTo}/${row.id}`, { state: row });
  };

  const handleRowLinkClick = (event: React.MouseEvent<HTMLAnchorElement>, row: T) => {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      event.stopPropagation();
      return;
    }

    event.preventDefault();
    event.stopPropagation();
    onRowClickHandle(row);
  };

  const handleAddClick = () => {
    if (onAddClick) {
      onAddClick();
      return;
    }

    onRowClickHandle(null);
  };

  const getExportValue = (row: T, column: Column<T>): string | number | boolean | Date => {
    if (isKeyColumn(column)) {
      return normalizeExportValue(row[column.key]);
    }

    const renderedText = getReactNodeText(column.render(row)).trim();
    if (renderedText) return renderedText;
    if (column.filterValue) return normalizeExportValue(column.filterValue(row));
    if (column.sortValue) return normalizeExportValue(column.sortValue(row));
    return "";
  };

  const handleExportToExcel = async () => {
    if (isExporting || loading || sortedData.length === 0 || visibleColumns.length === 0) return;

    setIsExporting(true);
    try {
      const rootStyles = getComputedStyle(document.documentElement);
      const excelPrimaryColor = rootStyles.getPropertyValue("--color-export-header").trim();
      const excelHeaderTextColor = rootStyles.getPropertyValue("--color-export-header-text").trim();
      const borderColor = rootStyles.getPropertyValue("--color-export-border").trim();
      const alternateRowColor = rootStyles.getPropertyValue("--color-export-row").trim();
      const surfaceColor = rootStyles.getPropertyValue("--color-export-surface").trim();

      const headerRow: Cell[] = visibleColumns.map(({ column }) => ({
        value: column.label,
        type: String,
        fontWeight: "bold",
        textColor: excelHeaderTextColor,
        backgroundColor: excelPrimaryColor,
        borderColor,
        borderStyle: "thin",
        alignVertical: "center",
        wrap: true,
        height: 28,
      }));

      const bodyRows: Cell[][] = sortedData.map((row, rowIndex) =>
        visibleColumns.map(({ column }) => {
          const value = getExportValue(row, column);
          const type =
            value instanceof Date
              ? Date
              : typeof value === "number"
                ? Number
                : typeof value === "boolean"
                  ? Boolean
                  : String;

          return {
            value: value instanceof Date ? toExcelDate(value) : value,
            type,
            format: value instanceof Date ? "dd.mm.yyyy" : undefined,
            backgroundColor: rowIndex % 2 === 1 ? alternateRowColor : surfaceColor,
            borderColor,
            borderStyle: "thin",
            alignVertical: "center",
            wrap: true,
          };
        }),
      );
      const sheetData: SheetData = [headerRow, ...bodyRows];
      const columnWidths = visibleColumns.map(({ column }) => {
        const maxContentLength = sortedData.reduce((maxLength, row) => {
          const cellLength = String(getExportValue(row, column)).length;
          return Math.max(maxLength, cellLength);
        }, column.label.length);

        return { width: Math.min(42, Math.max(12, maxContentLength + 2)) };
      });
      const pathParts = location.pathname.split("/").filter(Boolean);
      const fallbackName =
        tableStateKey ??
        pathParts[pathParts.length - 1] ??
        "table";
      const baseFileName = sanitizeExportFileName(exportFileName ?? fallbackName);
      const today = new Date();
      const dateSuffix = `${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, "0")}-${String(today.getDate()).padStart(2, "0")}`;
      const [
        { default: writeXlsxFile },
        {
          getCellAddress,
          getOrderOfSiblings,
          getSelfClosingTagMarkup,
          insertElementMarkupAccordingToOrderOfSiblings,
        },
      ] = await Promise.all([
        import("write-excel-file/browser"),
        import("write-excel-file/utility"),
      ]);
      const filterRange = `${getCellAddress(0, 0)}:${getCellAddress(
        sheetData.length - 1,
        visibleColumns.length - 1,
      )}`;
      const autoFilterFeature: Feature<File | Blob | ArrayBuffer> = {
        files: {
          transform: {
            "xl/worksheets/sheet{id}.xml": {
              transform: (xml) => {
                if (xml.includes("<autoFilter")) return xml;
                const worksheetOrder = getOrderOfSiblings(
                  "xl/worksheets/sheet{id}.xml",
                  "worksheet",
                );
                if (!worksheetOrder) return xml;

                return insertElementMarkupAccordingToOrderOfSiblings(
                  xml,
                  getSelfClosingTagMarkup("autoFilter", { ref: filterRange }),
                  worksheetOrder,
                  "worksheet",
                );
              },
            },
          },
        },
      };

      await writeXlsxFile(
        sheetData,
        {
          sheet: "Данные",
          columns: columnWidths,
          stickyRowsCount: 1,
          showGridLines: false,
        },
        {
          fontFamily: "Arial",
          fontSize: 12,
          features: [autoFilterFeature],
        },
      ).toFile(`${baseFileName}-${dateSuffix}.xlsx`);
    } catch (error) {
      console.error("Не удалось экспортировать таблицу в Excel", error);
    } finally {
      setIsExporting(false);
    }
  };

  const showSettingsButton = columnsWithId.length > 0;
  const canCustomizeColumns = columnsWithId.length > 1;
  const shouldStretchSingleRow = loading || visibleData.length === 0;
  const shouldAddSingleRowSpacing = !loading && visibleData.length === 1;

  return (
    <div className={`${styles.tableWrapper} ${styles[`density_${rowDensity}`]} ${wrapperClassName ?? ""}`} ref={wrapperRef}>
      {typeof searchText === "string" && onSearchTextChange && (
        <label className={styles.tableSearch}>
          <SearchRoundedIcon fontSize="small" />
          <input
            ref={searchInputRef}
            type="text"
            aria-label="Поиск по таблице"
            value={searchText}
            onChange={(event) => onSearchTextChange(event.target.value)}
            placeholder={searchPlaceholder}
          />
          {searchText && (
            <button
              type="button"
              className={styles.searchClear}
              onClick={() => {
                onSearchTextChange("");
                searchInputRef.current?.focus();
              }}
              aria-label="Очистить поиск"
              title="Очистить поиск"
            >
              <CloseRoundedIcon fontSize="small" />
            </button>
          )}
        </label>
      )}

      <table className={styles.table}>
        <thead>
          <tr>
            {visibleColumns.map(({ id, column }) => {
              const columnFiltered = isColumnFiltered(id);

              return (
                <th key={id} onClick={() => handleSort(id)} className={styles.sortable}>
                  <div className={styles.headerCell}>
                    <span className={styles.headerLabel}>{column.label}</span>

                    <div className={styles.headerActions}>
                      {sortColumnId === id && (
                        <span className={styles.sortArrow}>{sortOrder === "asc" ? "▲" : "▼"}</span>
                      )}

                      <button
                        type="button"
                        className={`${styles.filterButton} ${columnFiltered ? styles.filterButtonActive : ""}`}
                        ref={(element) => {
                          filterButtonRefs.current[id] = element;
                        }}
                        onClick={(event) => {
                          event.stopPropagation();
                          handleFilterButtonClick(id);
                        }}
                        aria-label={`Фильтр по столбцу ${column.label}`}
                        title={columnFiltered ? `На столбце "${column.label}" установлен фильтр` : `Фильтр по столбцу ${column.label}`}
                      >
                        <FilterListRoundedIcon fontSize="small" />
                        {columnFiltered && <span className={styles.filterButtonDot} />}
                      </button>
                    </div>
                  </div>
                </th>
              );
            })}
          </tr>
        </thead>

        <tbody
          ref={tbodyRef}
          className={`${styles.scrollableTbody} ${shouldStretchSingleRow ? styles.scrollableTbodyState : ""} ${shouldAddSingleRowSpacing ? styles.scrollableTbodySingleRow : ""}`}
          onScroll={handleTableScroll}
        >
          {loading ? (
            <tr className={styles.stateRow}>
              <td colSpan={Math.max(visibleColumns.length, 1)} className={`${styles.textAlign} ${styles.stateCell}`}>
                <LoadingSpinner />
              </td>
            </tr>
          ) : visibleData.length > 0 ? (
            visibleData.map((row) => (
              <tr
                key={String(row.id)}
                onClick={() => onRowClickHandle(row)}
              >
                {visibleColumns.map(({ id, column }) => (
                  <td
                    key={id}
                    title={getCellText(row, column)}
                    className={routeTo ? styles.routedCell : undefined}
                  >
                    {routeTo ? (
                      <a
                        href={`${routeTo}/${row.id}`}
                        className={styles.rowLink}
                        onClick={(event) => handleRowLinkClick(event, row)}
                      >
                        {highlightNode(getCellValue(row, column), searchQuery)}
                      </a>
                    ) : highlightNode(getCellValue(row, column), searchQuery)}
                  </td>
                ))}
              </tr>
            ))
          ) : (
            <tr className={styles.stateRow}>
              <td colSpan={Math.max(visibleColumns.length, 1)} className={`${styles.textAlign} ${styles.stateCell}`}>
                По такому запросу ничего не найдено
              </td>
            </tr>
          )}
        </tbody>

        <tfoot>
          <tr>
            <td colSpan={Math.max(visibleColumns.length, 1)}>
              {showSettingsButton && (
                <button
                  type="button"
                  className={styles.exportButton}
                  onClick={() => void handleExportToExcel()}
                  disabled={loading || isExporting || sortedData.length === 0}
                  aria-label="Экспортировать таблицу в Excel"
                  title={
                    isExporting
                      ? "Формирование Excel-файла..."
                      : `Экспортировать в Excel (${sortedData.length} строк)`
                  }
                >
                  <FileDownloadRoundedIcon />
                </button>
              )}

              {showSettingsButton && (
                <button
                  type="button"
                  ref={settingsButtonRef}
                  className={`${styles.settingsButton} ${areColumnsCustomized ? styles.settingsButtonActive : ""}`}
                  onClick={() => {
                    setColumnsMenuOpen((current) => !current);
                    setOpenFilterColumnId(null);
                  }}
                  aria-label="Настройка колонок"
                  title="Настройка колонок"
                >
                  <SettingsRoundedIcon />
                  {areColumnsCustomized && <span className={styles.settingsButtonDot} />}
                </button>
              )}

              {!loading && addOption && (
                <div className={styles.addButton} onClick={handleAddClick}>
                  +
                </div>
              )}
            </td>
          </tr>
        </tfoot>
      </table>

      {openFilterColumnId &&
        filterMenuPosition &&
        createPortal(
          (() => {
            if (!visibleColumns.some(({ id }) => id === openFilterColumnId)) return null;

            const selectedValues = getSelectedValues(openFilterColumnId);
            const visibleFilterOptions = matchFilterValues(filterOptionsByColumn[openFilterColumnId] ?? [], filterSearchText);

            return (
              <div
                ref={filterMenuRef}
                className={styles.filterMenu}
                style={{
                  left: `${filterMenuPosition.left}px`,
                  top: `${filterMenuPosition.top}px`,
                  maxHeight: `${filterMenuPosition.maxHeight}px`,
                }}
                onClick={(event) => event.stopPropagation()}
              >
                <label className={styles.filterSearch}>
                  <SearchRoundedIcon fontSize="small" />
                  <input
                    type="text"
                    value={filterSearchText}
                    onChange={(event) => handleFilterSearchChange(openFilterColumnId, event.target.value)}
                    placeholder="Поиск"
                  />
                </label>

                <Checkbox
                  size="sm"
                  checked={visibleFilterOptions.length > 0 && visibleFilterOptions.every((value) => selectedValues.includes(value))}
                  onChange={(event) => handleToggleSelectAll(openFilterColumnId, event.target.checked)}
                  label="Выделить все"
                  labelClassName={styles.filterOption}
                />

                <div className={styles.filterOptionsList}>
                  {visibleFilterOptions.map((value) => (
                    <Checkbox
                      key={value}
                      size="sm"
                      checked={selectedValues.includes(value)}
                      onChange={() => handleToggleFilterValue(openFilterColumnId, value)}
                      label={
                        <>
                          <span className={styles.filterOptionLabel} title={displayFilterValue(value)}>
                            {highlightMatches(displayFilterValue(value), filterSearchText)}
                          </span>
                          <span className={styles.filterOptionCount}>
                            ({filterOptionStatsByColumn[openFilterColumnId]?.[value] ?? 0})
                          </span>
                        </>
                      }
                      labelClassName={styles.filterOption}
                    />
                  ))}

                  {visibleFilterOptions.length === 0 && (
                    <div className={styles.filterEmpty}>Ничего не найдено</div>
                  )}
                </div>

                <div className={styles.filterMenuActions}>
                  <Button
                    size="sm"
                    variant="secondary"
                    onClick={() => resetColumnFilter(openFilterColumnId)}
                  >
                    Сбросить
                  </Button>
                  <Button
                    size="sm"
                    variant="primary"
                    onClick={() => setOpenFilterColumnId(null)}
                  >
                    Готово
                  </Button>
                </div>
              </div>
            );
          })(),
          document.body,
        )}

      {columnsMenuOpen &&
        columnsMenuPosition &&
        createPortal(
          <div
            ref={settingsMenuRef}
            className={`${styles.filterMenu} ${styles.columnsMenu}`}
            style={{
              left: `${columnsMenuPosition.left}px`,
              top: `${columnsMenuPosition.top}px`,
              maxHeight: `${columnsMenuPosition.maxHeight}px`,
            }}
            onClick={(event) => event.stopPropagation()}
          >
            <div className={styles.columnsMenuTitle}>Настройки таблицы</div>

            <div className={styles.presetSection}>
              <div className={styles.sectionTitle}>Пресеты</div>
              <div className={styles.presetControls}>
                <select
                  className={styles.presetSelect}
                  value={activePreset?.id ?? ""}
                  onChange={handlePresetSelection}
                  aria-label="Пресет настроек таблицы"
                >
                  <option value="">Без пресета</option>
                  {presetStore.presets.map((preset) => (
                    <option key={preset.id} value={preset.id}>
                      {preset.name}
                    </option>
                  ))}
                </select>

                <button
                  type="button"
                  className={styles.presetActionButton}
                  onClick={handleSaveActivePreset}
                  disabled={!activePreset}
                  aria-label="Сохранить изменения в пресете"
                  title="Сохранить изменения в пресете"
                >
                  <SaveRoundedIcon fontSize="inherit" />
                </button>
                <button
                  type="button"
                  className={styles.presetActionButton}
                  onClick={() => {
                    setIsPresetEditorOpen((current) => !current);
                    setNewPresetName("");
                  }}
                  aria-label="Создать пресет"
                  title="Создать пресет"
                >
                  <AddRoundedIcon fontSize="inherit" />
                </button>
                <button
                  type="button"
                  className={`${styles.presetActionButton} ${styles.presetDeleteButton}`}
                  onClick={handleDeleteActivePreset}
                  disabled={!activePreset}
                  aria-label="Удалить пресет"
                  title="Удалить пресет"
                >
                  <DeleteOutlineRoundedIcon fontSize="inherit" />
                </button>
              </div>

              {isPresetEditorOpen && (
                <form className={styles.presetEditor} onSubmit={handleCreatePreset}>
                  <input
                    className={styles.presetNameInput}
                    value={newPresetName}
                    onChange={(event) => setNewPresetName(event.target.value)}
                    maxLength={40}
                    placeholder="Название пресета"
                    aria-label="Название нового пресета"
                    autoFocus
                  />
                  <button
                    type="submit"
                    className={styles.presetCreateButton}
                    disabled={!normalizedNewPresetName || isPresetNameDuplicate}
                  >
                    Создать
                  </button>
                  {isPresetNameDuplicate && (
                    <span className={styles.presetError} role="alert">
                      Такое название уже есть
                    </span>
                  )}
                </form>
              )}
            </div>

            <div className={styles.densitySection}>
              <div className={styles.sectionTitle}>Плотность строк</div>
              <div className={styles.densityOptions}>
                {ROW_DENSITY_OPTIONS.map((option) => (
                  <button
                    key={option.value}
                    type="button"
                    className={`${styles.densityOptionButton} ${
                      rowDensity === option.value ? styles.densityOptionButtonActive : ""
                    }`}
                    onClick={() => setRowDensity(option.value)}
                  >
                    {option.label}
                  </button>
                ))}
              </div>
            </div>

            {canCustomizeColumns && (
              <>
                <div className={styles.sectionTitle}>Порядок и видимость</div>
                <div className={styles.filterOptionsList}>
                  {orderedColumnIds.map((columnId, index) => {
                    const columnEntry = columnsById[columnId];
                    if (!columnEntry) return null;

                    const { id, column } = columnEntry;
                    const checked = visibleColumnIds.includes(id);
                    const isLastVisible = checked && visibleColumnIds.length === 1;

                    return (
                      <div className={styles.columnSettingsRow} key={id}>
                        <Checkbox
                          size="sm"
                          checked={checked}
                          disabled={isLastVisible}
                          onChange={() => handleToggleVisibleColumn(id)}
                          label={<span className={styles.filterOptionLabel}>{column.label}</span>}
                          labelClassName={styles.filterOption}
                        />

                        <div className={styles.columnOrderActions}>
                          <button
                            type="button"
                            className={styles.columnOrderButton}
                            onClick={() => handleMoveColumn(id, "up")}
                            disabled={index === 0}
                            aria-label={`Поднять колонку ${column.label}`}
                            title={`Поднять колонку ${column.label}`}
                          >
                            <ArrowUpwardRoundedIcon fontSize="inherit" />
                          </button>
                          <button
                            type="button"
                            className={styles.columnOrderButton}
                            onClick={() => handleMoveColumn(id, "down")}
                            disabled={index === orderedColumnIds.length - 1}
                            aria-label={`Опустить колонку ${column.label}`}
                            title={`Опустить колонку ${column.label}`}
                          >
                            <ArrowDownwardRoundedIcon fontSize="inherit" />
                          </button>
                        </div>
                      </div>
                    );
                  })}
                </div>
              </>
            )}

            <div className={styles.filterMenuActions}>
              <Button size="sm" variant="secondary" onClick={resetTableSettings}>
                По умолчанию
              </Button>
              <Button size="sm" variant="primary" onClick={() => setColumnsMenuOpen(false)}>
                Готово
              </Button>
            </div>
          </div>,
          document.body,
        )}
    </div>
  );
}

export default GenericTable;
