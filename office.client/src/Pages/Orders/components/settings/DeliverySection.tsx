import { useCallback, useDeferredValue, useMemo, useState } from "react";
import { useNotifications } from "@toolpad/core";
import ErrorOutlineRoundedIcon from "@mui/icons-material/ErrorOutlineRounded";
import EventOutlinedIcon from "@mui/icons-material/EventOutlined";
import SearchRoundedIcon from "@mui/icons-material/SearchRounded";
import Button from "../../../../Components/Button/Button";
import LoadingSpinner from "../../../../Components/LoadingSpinner/LoadingSpinner";
import Select from "../../../../Components/Select/Select";
import StatePanel from "../../../../Components/StatePanel/StatePanel";
import { getDeliveryOffsets, getOrdersErrorMessage, saveDeliveryOffset } from "../../orders.api";
import { formatOffset } from "../../orders.format";
import type { DeliveryOffsets, OrdersBootstrap } from "../../orders.types";
import { useLoader } from "../../useOrdersBase";
import shared from "../../Orders.module.css";
import styles from "../../OrdersSettings.module.css";

/** Сдвиг доставки по торговым точкам: у каждого типа заказа свой. */
export default function DeliverySection({ base }: { base: OrdersBootstrap }) {
  const [ruleId, setRuleId] = useState(base.rules[0]?.id ?? 0);

  if (!ruleId) {
    return (
      <section className={shared.panel}>
        <StatePanel icon={<EventOutlinedIcon />} title="Типов заказов нет" text="Сдвиг доставки задаётся отдельно для каждого типа заказа." />
      </section>
    );
  }

  return (
    <OffsetsEditor key={ruleId} ruleId={ruleId} ruleSwitch={(
      <Select
        label="Тип заказа"
        hideLabel
        wrapperClassName={`${shared.compactField} ${styles.typeSwitch}`}
        options={base.rules.map((rule) => ({ value: String(rule.id), label: rule.name }))}
        value={String(ruleId)}
        onChange={(event) => setRuleId(Number(event.target.value))}
      />
    )} />
  );
}

/** Варианты сдвига; значение из базы вне допустимых границ тоже показываем, иначе поле было бы пустым. */
function offsetOptions({ min, max, baseShipment }: DeliveryOffsets, current: number) {
  const offsets = Array.from({ length: max - min + 1 }, (_, index) => min + index);
  if (!offsets.includes(current)) offsets.push(current);
  return offsets
    .sort((left, right) => left - right)
    .map((offset) => ({ value: String(offset), label: formatOffset(offset, baseShipment) }));
}

function OffsetsEditor({ ruleId, ruleSwitch }: { ruleId: number; ruleSwitch: React.ReactNode }) {
  const notifications = useNotifications();
  const loadOffsets = useCallback(() => getDeliveryOffsets(ruleId), [ruleId]);
  const { data, error, reload } = useLoader(loadOffsets);
  const [query, setQuery] = useState("");
  const deferredQuery = useDeferredValue(query);
  // выбранное, но ещё не сохранённое: после отказа сервера поле возвращается к прежнему значению
  const [saving, setSaving] = useState<Record<string, number>>({});

  const visible = useMemo(() => {
    const needle = deferredQuery.trim().toLocaleLowerCase("ru-RU");
    return (data?.stores ?? []).filter((store) => store.name.toLocaleLowerCase("ru-RU").includes(needle));
  }, [data, deferredQuery]);

  const save = async (storeGuid: string, storeName: string, offset: number) => {
    setSaving((prev) => ({ ...prev, [storeGuid]: offset }));
    try {
      await saveDeliveryOffset(ruleId, storeGuid, offset);
      notifications.show(`«${storeName}»: сдвиг сохранён`, { severity: "success", autoHideDuration: 2500 });
    } catch (reason) {
      notifications.show(getOrdersErrorMessage(reason, "Не удалось сохранить сдвиг."), { severity: "error", autoHideDuration: 5000 });
    }
    await reload();
    setSaving((prev) => Object.fromEntries(Object.entries(prev).filter(([guid]) => guid !== storeGuid)));
  };

  if (!data) {
    return (
      <section className={shared.panel}>
        <header className={shared.panelHeader}>{ruleSwitch}</header>
        {error ? (
          <StatePanel tone="error" icon={<ErrorOutlineRoundedIcon />} title="Сдвиги не загрузились" text="Проверьте соединение и повторите попытку."
            action={<Button variant="primary" onClick={() => void reload()}>Повторить</Button>} />
        ) : <div className={shared.loading}><LoadingSpinner size={56} label="Загружаем торговые точки…" /></div>}
      </section>
    );
  }

  return (
    <section className={`${shared.panel} ${styles.items}`} aria-label="Сдвиг доставки">
      <div className={styles.itemsToolbar}>
        {ruleSwitch}
        <label className={shared.searchField}>
          <SearchRoundedIcon aria-hidden="true" />
          <span className={shared.srOnly}>Поиск по торговым точкам</span>
          <input type="search" value={query} onChange={(event) => setQuery(event.target.value)} placeholder="Торговая точка" />
        </label>
      </div>

      {visible.length === 0 ? (
        <StatePanel icon={<EventOutlinedIcon />} title="Торговых точек не найдено" text={data.stores.length === 0 ? "Нет действующих точек с кодом ТТ." : "Измените запрос."} />
      ) : (
        <div role="table" aria-label="Торговые точки">
          <div className={styles.offsetHead} role="row">
            <span role="columnheader">Торговая точка</span>
            <span role="columnheader">Сдвиг и ближайшая доставка</span>
          </div>
          {visible.map((store) => {
            const offset = saving[store.guid] ?? store.offset;
            return (
              <div key={store.guid} className={styles.offsetRow} role="row">
                <span role="cell" className={styles.offsetStore}>{store.name}</span>
                <div role="cell">
                  <Select
                    label={`Сдвиг доставки: ${store.name}`}
                    hideLabel
                    wrapperClassName={shared.compactField}
                    options={offsetOptions(data, offset)}
                    value={String(offset)}
                    disabled={store.guid in saving}
                    onChange={(event) => void save(store.guid, store.name, Number(event.target.value))}
                  />
                </div>
              </div>
            );
          })}
        </div>
      )}
    </section>
  );
}
