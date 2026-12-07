import CheckRoundedIcon from "@mui/icons-material/CheckRounded";
import type { StudyMenuCategory } from "../studyMenu.types";
import styles from "../StudyMenuEditor.module.css";

type CategoryGroup = {
  category: StudyMenuCategory;
  subcategories: StudyMenuCategory[];
};

type CategoryPickerProps = {
  groups: readonly CategoryGroup[];
  value: readonly number[];
  onChange: (next: number[]) => void;
};

/** Категории строками: слева категория, справа её подкатегории. Каждая отмечается отдельно. */
export default function CategoryPicker({ groups, value, onChange }: CategoryPickerProps) {
  const toggle = (categoryId: number, checked: boolean) =>
    onChange(checked ? [...value, categoryId] : value.filter((selectedId) => selectedId !== categoryId));

  return (
    <div className={styles.categoryPicker}>
      {groups.map(({ category, subcategories }) => (
        <div key={category.id} className={styles.categoryPickerRow}>
          <Chip category={category} isTop checked={value.includes(category.id)} onToggle={toggle} />
          {subcategories.length > 0 ? (
            <div className={styles.categoryPickerSubs}>
              {subcategories.map((subcategory) => (
                <Chip key={subcategory.id} category={subcategory} checked={value.includes(subcategory.id)} onToggle={toggle} />
              ))}
            </div>
          ) : null}
        </div>
      ))}
    </div>
  );
}

type ChipProps = {
  category: StudyMenuCategory;
  checked: boolean;
  isTop?: boolean;
  onToggle: (categoryId: number, checked: boolean) => void;
};

function Chip({ category, checked, isTop, onToggle }: ChipProps) {
  return (
    <label className={styles.chipLabel}>
      <input
        type="checkbox"
        className={styles.chipInput}
        checked={checked}
        onChange={(event) => onToggle(category.id, event.target.checked)}
      />
      <span className={styles.chip} data-level={isTop ? "top" : "sub"}>
        {checked ? <CheckRoundedIcon className={styles.chipCheck} aria-hidden="true" /> : null}
        <span>{category.title}</span>
      </span>
    </label>
  );
}
