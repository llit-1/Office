import { useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import CategoryOutlinedIcon from "@mui/icons-material/CategoryOutlined";
import CloudDownloadOutlinedIcon from "@mui/icons-material/CloudDownloadOutlined";
import ErrorOutlineRoundedIcon from "@mui/icons-material/ErrorOutlineRounded";
import RestaurantMenuRoundedIcon from "@mui/icons-material/RestaurantMenuRounded";
import { useDispatch } from "react-redux";
import Button from "../../Components/Button/Button";
import ConfirmModal from "../../Components/ConfirmModal/ConfirmModal";
import LoadingSpinner from "../../Components/LoadingSpinner/LoadingSpinner";
import StatePanel from "../../Components/StatePanel/StatePanel";
import { getFriendlyErrorMessage } from "../../Services/api";
import { pathSet, visibleSet } from "../../Store/stateForBackButtonSlice";
import { titleSet } from "../../Store/stateForPageTitleSlice";
import CatalogCard from "./components/CatalogCard";
import CategoriesModal from "./components/CategoriesModal";
import ItemEditorModal from "./components/ItemEditorModal";
import SearchField from "./components/SearchField";
import {
  deleteStudyMenuItem,
  fetchEditorStudyMenu,
  importStudyMenuFromTilda,
  reorderStudyMenuItems,
} from "./studyMenu.api";
import type { StudyMenu, StudyMenuItem } from "./studyMenu.types";
import { describeItemCategories, filterStudyMenuItems, moveById } from "./studyMenu.utils";
import { useStudyMenu } from "./useStudyMenu";
import catalogStyles from "./StudyMenu.module.css";
import styles from "./StudyMenuEditor.module.css";

type ItemModalState = { open: false } | { open: true; item: StudyMenuItem | null };

export default function StudyMenuEditor() {
  const dispatch = useDispatch();
  const { state, reload, setState } = useStudyMenu(fetchEditorStudyMenu);
  const [query, setQuery] = useState("");
  const [itemModal, setItemModal] = useState<ItemModalState>({ open: false });
  const [categoriesOpen, setCategoriesOpen] = useState(false);
  const [deleting, setDeleting] = useState<StudyMenuItem | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ tone: "error" | "info"; text: string } | null>(null);

  useEffect(() => {
    dispatch(pathSet({ path: "/StudyMenu" }));
    dispatch(visibleSet({ visible: true }));
    dispatch(titleSet({ title: "Учебное меню: редактор" }));
  }, [dispatch]);

  const menu = state.status === "ready" ? state.menu : null;
  const marks = useMemo(
    () => [...new Set(menu?.items.map((item) => item.mark).filter(Boolean) ?? [])].sort(),
    [menu],
  );
  const deferredQuery = useDeferredValue(query);
  const visibleItems = useMemo(
    () => (menu ? filterStudyMenuItems(menu.items, { categories: menu.categories, topCategoryId: null, subcategoryId: null, query: deferredQuery }) : []),
    [menu, deferredQuery],
  );
  const captions = useMemo(
    () => new Map(menu?.items.map((item) => [item.id, describeItemCategories(menu.categories, item.categoryIds) || "Без категории"]) ?? []),
    [menu],
  );
  const lacksThumbnails = menu?.items.some((item) => item.imageVersion && !item.hasThumbnail) ?? false;

  // Обработчики карточек не пересоздаются: иначе каждая из сотни карточек перерисуется на любое действие.
  const menuRef = useRef(menu);
  useLayoutEffect(() => {
    menuRef.current = menu;
  });

  const updateMenu = useCallback(
    (change: (current: StudyMenu) => StudyMenu) =>
      setState((current) => (current.status === "ready" ? { status: "ready", menu: change(current.menu) } : current)),
    [setState],
  );

  const run = useCallback(async (action: () => Promise<void>, fallback: string) => {
    setBusy(true);
    setMessage(null);
    try {
      await action();
    } catch (error) {
      setMessage({ tone: "error", text: getFriendlyErrorMessage(error, fallback) });
    } finally {
      setBusy(false);
    }
  }, []);

  const openItem = useCallback((item: StudyMenuItem) => setItemModal({ open: true, item }), []);

  /** Перечитывает меню, не показывая загрузку: открытые окна при этом не закрываются. */
  const refresh = async () => {
    const fresh = await fetchEditorStudyMenu();
    setState({ status: "ready", menu: fresh });
  };

  const handleSaved = (saved: StudyMenuItem) => {
    updateMenu((current) => {
      const exists = current.items.some((item) => item.id === saved.id);
      return {
        ...current,
        items: exists ? current.items.map((item) => (item.id === saved.id ? saved : item)) : [...current.items, saved],
      };
    });
    setItemModal({ open: false });
  };

  const moveItem = useCallback((item: StudyMenuItem, offset: -1 | 1) => {
    const current = menuRef.current;
    if (!current) return;
    const reordered = moveById(current.items, item.id, offset);
    void run(async () => {
      await reorderStudyMenuItems(reordered.map((entry) => entry.id));
      updateMenu((latest) => ({ ...latest, items: reordered }));
    }, "Не удалось изменить порядок.");
  }, [run, updateMenu]);

  const requestDelete = (item: StudyMenuItem) => {
    setItemModal({ open: false });
    setDeleting(item);
  };

  const confirmDelete = () => {
    if (!deleting) return;
    const itemId = deleting.id;
    setDeleting(null);
    void run(async () => {
      await deleteStudyMenuItem(itemId);
      updateMenu((current) => ({ ...current, items: current.items.filter((item) => item.id !== itemId) }));
    }, "Не удалось удалить позицию.");
  };

  const importFromTilda = () =>
    void run(async () => {
      const result = await importStudyMenuFromTilda();
      const failed = result.imagesFailed > 0 ? `, без фото: ${result.imagesFailed}` : "";
      const thumbnails = result.thumbnailsAdded > 0 ? `, уменьшенных фото: ${result.thumbnailsAdded}` : "";
      await refresh();
      setMessage({ tone: "info", text: `Перенесено позиций: ${result.itemsAdded}, категорий: ${result.categoriesAdded}${failed}${thumbnails}.` });
    }, "Не удалось перенести меню.");

  if (state.status === "loading") {
    return (
      <div className={styles.loading}>
        <LoadingSpinner />
      </div>
    );
  }

  if (state.status === "error") {
    return (
      <div className={styles.page}>
        <StatePanel
          tone="error"
          icon={<ErrorOutlineRoundedIcon />}
          title={state.message}
          action={<Button onClick={reload}>Повторить</Button>}
        />
      </div>
    );
  }

  const isSearching = deferredQuery.trim().length > 0;
  const categories = state.menu.categories;
  const isEmpty = state.menu.items.length === 0;

  return (
    <div className={styles.page}>
      <div className={styles.toolbar}>
        <SearchField value={query} placeholder="Название, ингредиент или метка" label="Поиск по меню" onChange={setQuery} />
        <div className={styles.toolbarActions}>
          {/* Фото, перенесённые до появления превью, весят по 90 КБ на карточку: повторный перенос докачает лёгкие копии. */}
          {isEmpty || lacksThumbnails ? (
            <Button leadingIcon={<CloudDownloadOutlinedIcon />} loading={busy} onClick={importFromTilda}>
              {isEmpty ? "Перенести с сайта" : "Облегчить фото с сайта"}
            </Button>
          ) : null}
          <Button leadingIcon={<CategoryOutlinedIcon />} onClick={() => setCategoriesOpen(true)}>
            Категории
          </Button>
          <Button variant="primary" leadingIcon={<AddRoundedIcon />} onClick={() => setItemModal({ open: true, item: null })}>
            Позиция
          </Button>
        </div>
      </div>

      {message ? (
        <p className={message.tone === "error" ? styles.formError : styles.info} role={message.tone === "error" ? "alert" : "status"}>
          {message.text}
        </p>
      ) : null}

      <div className={catalogStyles.scroller}>
        {visibleItems.length === 0 ? (
          <StatePanel
            icon={<RestaurantMenuRoundedIcon />}
            title={isSearching ? "Ничего не найдено" : "Позиций пока нет"}
          />
        ) : (
          <ul className={catalogStyles.grid} aria-label="Позиции">
            {visibleItems.map((item, index) => (
              <li key={item.id}>
                <CatalogCard
                  item={item}
                  caption={captions.get(item.id) ?? ""}
                  badge={item.isHidden ? "Скрыта" : item.mark || undefined}
                  isDimmed={item.isHidden}
                  onOpen={openItem}
                  onMove={isSearching ? undefined : moveItem}
                  canMoveBack={!busy && index > 0}
                  canMoveForward={!busy && index < visibleItems.length - 1}
                />
              </li>
            ))}
          </ul>
        )}
      </div>

      <ItemEditorModal
        isOpen={itemModal.open}
        item={itemModal.open ? itemModal.item : null}
        categories={categories}
        marks={marks}
        onClose={() => setItemModal({ open: false })}
        onSaved={handleSaved}
        onDelete={requestDelete}
      />

      <CategoriesModal
        isOpen={categoriesOpen}
        categories={categories}
        onClose={() => setCategoriesOpen(false)}
        onChanged={(next) => updateMenu((current) => ({ ...current, categories: next }))}
        onDeleted={() => void run(refresh, "Не удалось обновить меню.")}
      />

      <ConfirmModal
        isOpen={deleting !== null}
        title="Удалить позицию?"
        message={deleting ? `«${deleting.title}» пропадёт из меню вместе с фото.` : ""}
        confirmLabel="Удалить"
        cancelLabel="Отмена"
        onCancel={() => setDeleting(null)}
        onConfirm={confirmDelete}
      />
    </div>
  );
}
