import { useCallback, useEffect, useState } from "react";
import { useNotifications } from "@toolpad/core";
import { useDispatch } from "react-redux";
import Input from "../../Components/Input/Input";
import LoadingSpinner from "../../Components/LoadingSpinner/LoadingSpinner";
import { callApi } from "../../Services/api";
import { pathSet, visibleSet } from "../../Store/stateForBackButtonSlice";
import { titleSet } from "../../Store/stateForPageTitleSlice";
import { fetchAssistantQuotas, saveAssistantQuota } from "./assistant.api";
import type { AssistantQuotaRow, AssistantQuotas } from "./assistant.types";
import { formatTokens, parseLimitInput } from "./assistant.utils";
import styles from "./Assistant.module.css";

type LimitCellProps = {
  row: AssistantQuotaRow;
  onSave: (userId: number, limit: number | null) => Promise<boolean>;
};

function LimitCell({ row, onSave }: LimitCellProps) {
  const initial = row.isPersonal ? String(row.limit) : "";
  const [value, setValue] = useState(initial);
  const [invalid, setInvalid] = useState(false);

  useEffect(() => setValue(initial), [initial]);

  const commit = async () => {
    const parsed = parseLimitInput(value);
    setInvalid(!parsed.ok);
    if (!parsed.ok || value.trim() === initial) return;

    const saved = await onSave(row.userId, parsed.limit);
    if (!saved) setValue(initial);
  };

  return (
    <Input
      label={`Лимит для ${row.fullName || row.login}`}
      labelVisible={false}
      size="small"
      inputMode="numeric"
      wrapperClassName={styles.limitInput}
      value={value}
      placeholder="по умолчанию"
      aria-invalid={invalid || undefined}
      onChange={(event) => setValue(event.target.value)}
      onBlur={() => void commit()}
      onKeyDown={(event) => {
        if (event.key === "Enter") event.currentTarget.blur();
      }}
    />
  );
}

/** Месячные лимиты токенов: у всех, кому выдан доступ к ассистенту. */
export default function AssistantLimits() {
  const dispatch = useDispatch();
  const notifications = useNotifications();
  const [quotas, setQuotas] = useState<AssistantQuotas | null>(null);

  const load = useCallback(async () => {
    const result = await callApi(fetchAssistantQuotas(), { notifications });
    if (result.ok) setQuotas(result.data);
  }, [notifications]);

  useEffect(() => {
    dispatch(pathSet({ path: "/Assistant" }));
    dispatch(visibleSet({ visible: true }));
    dispatch(titleSet({ title: "Лимиты ИИ-ассистента" }));
    void load();
  }, [dispatch, load]);

  const save = async (userId: number, limit: number | null) => {
    const result = await callApi(saveAssistantQuota(userId, limit), { notifications, successMessage: "Лимит сохранён" });
    if (result.ok) await load();
    return result.ok;
  };

  if (!quotas) {
    return <div className={styles.messagesEmpty}><LoadingSpinner /></div>;
  }

  return (
    <div className={styles.limitsPage}>
      <p className={styles.limitsNote}>
        {`По умолчанию ${formatTokens(quotas.defaultLimit)} токенов в месяц. Пустое поле возвращает значение по умолчанию.`}
      </p>

      <table className={styles.limitsTable}>
        <thead>
          <tr>
            <th>Сотрудник</th>
            <th>Израсходовано</th>
            <th>Лимит, токенов</th>
          </tr>
        </thead>
        <tbody>
          {quotas.users.map((row) => (
            <tr key={row.userId}>
              <td>{row.fullName || row.login}</td>
              <td data-numeric="">{`${formatTokens(row.used)} из ${formatTokens(row.limit)}`}</td>
              <td><LimitCell row={row} onSave={save} /></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
