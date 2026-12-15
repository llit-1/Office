import type { AssistantMode } from "../assistant.types";
import styles from "../Assistant.module.css";

type ModeSelectProps = {
  modes: readonly AssistantMode[];
  value: string;
  disabled: boolean;
  onChange: (mode: string) => void;
};

/** Режим ответа чата. Один режим выбирать не из чего: тогда переключателя нет. */
export default function ModeSelect({ modes, value, disabled, onChange }: ModeSelectProps) {
  if (modes.length < 2) return null;

  const current = modes.find((mode) => mode.id === value);

  return (
    <select
      className={styles.modeSelect}
      value={current ? value : modes[0].id}
      disabled={disabled}
      onChange={(event) => onChange(event.target.value)}
      aria-label="Режим ответа"
      title={current?.description}
    >
      {modes.map((mode) => (
        <option key={mode.id} value={mode.id} title={mode.description}>{mode.title}</option>
      ))}
    </select>
  );
}
