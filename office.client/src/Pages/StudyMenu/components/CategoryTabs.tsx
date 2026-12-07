import type { StudyMenuCategory } from "../studyMenu.types";
import styles from "../StudyMenu.module.css";

type CategoryTabsProps = {
  label: string;
  categories: readonly StudyMenuCategory[];
  selectedId: number | null;
  onSelect: (categoryId: number | null) => void;
};

/** Лента категорий в стиле сегментов портала; «Все» снимает выбор. */
export default function CategoryTabs({ label, categories, selectedId, onSelect }: CategoryTabsProps) {
  return (
    <div className={styles.tabs} role="tablist" aria-label={label}>
      <Tab title="Все" isActive={selectedId === null} onClick={() => onSelect(null)} />
      {categories.map((category) => (
        <Tab key={category.id} title={category.title} isActive={selectedId === category.id} onClick={() => onSelect(category.id)} />
      ))}
    </div>
  );
}

function Tab({ title, isActive, onClick }: { title: string; isActive: boolean; onClick: () => void }) {
  return (
    <button type="button" role="tab" aria-selected={isActive} className={styles.tab} data-active={isActive || undefined} onClick={onClick}>
      {title}
    </button>
  );
}
