import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import GenericTable, { type Column } from "../../../Components/GenericTable/GenericTable";
import useDebouncedValue from "../../../Hooks/useDebouncedValue";
import usePersistedSearchText from "../../../Hooks/usePersistedSearchText";
import { callApi, get } from "../../../Services/api";
import type { TTListItem } from "../ttModels";
import { formatDate } from "../ttUtils";

const tableStateKey = "tt-factory-list";

const columns: Column<TTListItem>[] = [
  { key: "name", label: "Наименование", responsivePriority: 0 },
  { key: "type", label: "Тип", responsivePriority: 1 },
  { key: "address", label: "Адрес", defaultVisible: true, responsivePriority: 3 },
  {
    label: "Дата открытия",
    sortValue: (row) => row.openDate ?? "",
    filterValue: (row) => formatDate(row.openDate),
    render: (row) => formatDate(row.openDate),
  },
  {
    label: "Дата закрытия",
    sortValue: (row) => row.closeDate ?? "",
    filterValue: (row) => formatDate(row.closeDate),
    render: (row) => formatDate(row.closeDate),
  },
];

export default function FactoryLocationsTab() {
  const navigate = useNavigate();
  const [searchText, setSearchText] = usePersistedSearchText(tableStateKey);
  const debouncedSearchText = useDebouncedValue(searchText);
  const [loading, setLoading] = useState(true);
  const [items, setItems] = useState<TTListItem[]>([]);

  useEffect(() => {
    let cancelled = false;

    const load = async () => {
      setLoading(true);
      const result = await callApi(get<TTListItem[]>("/TT/list", { params: { group: "factory" } }));

      if (!cancelled) {
        if (result.ok) {
          setItems(result.data);
        }
        setLoading(false);
      }
    };

    void load();

    return () => {
      cancelled = true;
    };
  }, []);

  return (
    <GenericTable<TTListItem>
      data={items}
      columns={columns}
      loading={loading}
      addOption
      onAddClick={() => navigate("/TT/Location/factory/new")}
      routeTo="/TT/Location/factory"
      tableStateKey={tableStateKey}
      searchPlaceholder="Поиск"
      searchText={searchText}
      onSearchTextChange={setSearchText}
      searchQuery={debouncedSearchText}
    />
  );
}
