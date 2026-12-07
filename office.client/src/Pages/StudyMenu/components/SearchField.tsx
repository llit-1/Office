import ClearRoundedIcon from "@mui/icons-material/ClearRounded";
import SearchRoundedIcon from "@mui/icons-material/SearchRounded";
import styles from "../StudyMenu.module.css";

type SearchFieldProps = {
  value: string;
  placeholder: string;
  label: string;
  onChange: (value: string) => void;
};

export default function SearchField({ value, placeholder, label, onChange }: SearchFieldProps) {
  return (
    <label className={styles.search}>
      <SearchRoundedIcon className={styles.searchIcon} aria-hidden="true" />
      <input
        type="search"
        value={value}
        placeholder={placeholder}
        aria-label={label}
        onChange={(event) => onChange(event.target.value)}
      />
      {value ? (
        <button type="button" className={styles.searchClear} aria-label="Очистить поиск" onClick={() => onChange("")}>
          <ClearRoundedIcon />
        </button>
      ) : null}
    </label>
  );
}
