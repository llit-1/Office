import { useEffect, useRef, type InputHTMLAttributes } from "react";
import styles from "./SelectCheckbox.module.css";

type SelectCheckboxProps = Omit<InputHTMLAttributes<HTMLInputElement>, "type" | "className"> & {
  indeterminate?: boolean;
};

/** Чекбокс выбора строки таблицы: без подписи, с состоянием «выбрано частично». */
export default function SelectCheckbox({ indeterminate = false, ...rest }: SelectCheckboxProps) {
  const ref = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (ref.current) ref.current.indeterminate = indeterminate;
  }, [indeterminate]);

  return <input ref={ref} type="checkbox" className={styles.checkbox} {...rest} />;
}
