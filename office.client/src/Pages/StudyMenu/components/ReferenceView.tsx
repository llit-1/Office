import { useDeferredValue, useMemo, useState, type ReactNode } from "react";
import RestaurantMenuRoundedIcon from "@mui/icons-material/RestaurantMenuRounded";
import StatePanel from "../../../Components/StatePanel/StatePanel";
import type { StudyMenu, StudyMenuItem } from "../studyMenu.types";
import { filterStudyMenuItems, getCompositionPreview, getSubcategories, getTopCategories, groupByTopCategory } from "../studyMenu.utils";
import CatalogCard from "./CatalogCard";
import CategoryTabs from "./CategoryTabs";
import SearchField from "./SearchField";
import StudyMenuItemDialog from "./StudyMenuItemDialog";
import styles from "../StudyMenu.module.css";

type ReferenceViewProps = {
  menu: StudyMenu;
  actions?: ReactNode;
};

/** Справочник: каталог карточек с поиском по названию, составу и метке. */
export default function ReferenceView({ menu, actions }: ReferenceViewProps) {
  const [topCategoryId, setTopCategoryId] = useState<number | null>(null);
  const [subcategoryId, setSubcategoryId] = useState<number | null>(null);
  const [query, setQuery] = useState("");
  const [openedItem, setOpenedItem] = useState<StudyMenuItem | null>(null);

  const topCategories = useMemo(() => getTopCategories(menu.categories), [menu.categories]);
  const subcategories = useMemo(
    () => (topCategoryId === null ? [] : getSubcategories(menu.categories, topCategoryId)),
    [menu.categories, topCategoryId],
  );
  // Поле ввода отвечает сразу, а сетка перестраивается, когда браузер свободен: на 150 карточках это заметно.
  const deferredQuery = useDeferredValue(query);
  const visibleItems = useMemo(
    () => filterStudyMenuItems(menu.items, { categories: menu.categories, topCategoryId, subcategoryId, query: deferredQuery }),
    [menu, topCategoryId, subcategoryId, deferredQuery],
  );
  const sections = useMemo(() => groupByTopCategory(menu.categories, menu.items), [menu]);
  const captions = useMemo(
    () => new Map(menu.items.map((item) => [item.id, getCompositionPreview(item.composition)])),
    [menu.items],
  );

  const isSearching = deferredQuery.trim().length > 0;
  const showSections = !isSearching && topCategoryId === null && sections.length > 1;

  const selectTopCategory = (categoryId: number | null) => {
    setTopCategoryId(categoryId);
    setSubcategoryId(null);
  };

  const renderGrid = (items: readonly StudyMenuItem[], label: string) => (
    <ul className={styles.grid} aria-label={label}>
      {items.map((item) => (
        <li key={item.id}>
          <CatalogCard
            item={item}
            caption={captions.get(item.id) ?? ""}
            badge={item.mark || undefined}
            onOpen={setOpenedItem}
          />
        </li>
      ))}
    </ul>
  );

  return (
    <div className={styles.catalog}>
      <div className={styles.controls}>
        <div className={styles.searchRow}>
          <SearchField value={query} placeholder="Название, ингредиент или метка" label="Поиск по меню" onChange={setQuery} />
          {actions}
        </div>
        {!isSearching && topCategories.length > 0 ? (
          <CategoryTabs label="Категории" categories={topCategories} selectedId={topCategoryId} onSelect={selectTopCategory} />
        ) : null}
        {!isSearching && subcategories.length > 0 ? (
          <CategoryTabs label="Подкатегории" categories={subcategories} selectedId={subcategoryId} onSelect={setSubcategoryId} />
        ) : null}
      </div>

      <div className={styles.scroller}>
        {visibleItems.length === 0 ? (
          <StatePanel icon={<RestaurantMenuRoundedIcon />} title={isSearching ? "Ничего не найдено" : "Здесь пока пусто"} />
        ) : showSections ? (
          sections.map((section) => (
            <section key={section.id} className={styles.section} aria-labelledby={`study-menu-section-${section.id}`}>
              <h2 id={`study-menu-section-${section.id}`} className={styles.sectionTitle}>
                {section.title}
                <span className={styles.sectionCount}>{section.items.length}</span>
              </h2>
              {renderGrid(section.items, section.title)}
            </section>
          ))
        ) : (
          renderGrid(visibleItems, isSearching ? `Найдено: ${visibleItems.length}` : "Позиции")
        )}
      </div>

      <StudyMenuItemDialog item={openedItem} onClose={() => setOpenedItem(null)} />
    </div>
  );
}
