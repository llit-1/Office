import type { ReactNode } from "react";
import CalculateOutlinedIcon from "@mui/icons-material/CalculateOutlined";
import EditNoteOutlinedIcon from "@mui/icons-material/EditNoteOutlined";
import InsightsOutlinedIcon from "@mui/icons-material/InsightsOutlined";
import MenuBookOutlinedIcon from "@mui/icons-material/MenuBookOutlined";
import ShoppingCartOutlinedIcon from "@mui/icons-material/ShoppingCartOutlined";
import TableChartOutlinedIcon from "@mui/icons-material/TableChartOutlined";
import styles from "../Assistant.module.css";

type Capability = {
  key: string;
  icon: ReactNode;
  title: string;
  text: string;
  example: string;
};

const FILES: Capability = {
  key: "files",
  icon: <TableChartOutlinedIcon />,
  title: "Разобрать файл",
  text: "Excel, Word, PDF до 25 МБ: посчитает, сравнит, найдёт расхождения, перескажет. Из больших таблиц читает начало.",
  example: "Сравни продажи по точкам за два месяца и покажи, где просели",
};

const LIBRARY: Capability = {
  key: "library",
  icon: <MenuBookOutlinedIcon />,
  title: "Найти в библиотеке знаний",
  text: "Ищет в регламентах и инструкциях, которые открыты вам, и отвечает выжимкой со ссылками на документы.",
  example: "Как оформить возврат брака поставщику?",
};

const ORDERS: Capability = {
  key: "orders",
  icon: <ShoppingCartOutlinedIcon />,
  title: "Разобрать заказы точек",
  text: "Что и сколько заказали ваши точки за последние три месяца: итоги, сравнения, состав заказов. Только смотрит, не оформляет.",
  example: "Сравни заказы моих точек за эту и прошлую неделю",
};

const REPORTS: Capability = {
  key: "reports",
  icon: <InsightsOutlinedIcon />,
  title: "Продажи и списания точек",
  text: "Отчёты франчайзи по вашим точкам: продажи, списания, возвраты, агрегаторы, отгрузки. Сведёт и сравнит периоды.",
  example: "Какие позиции лучше всего продавались на моей точке в ноябре?",
};

const WRITING: Capability = {
  key: "writing",
  icon: <EditNoteOutlinedIcon />,
  title: "Написать текст",
  text: "Письмо, объявление, черновик регламента, ответ гостю. Может сразу отдать файлом Word, Excel или PDF.",
  example: "Напиши вежливое письмо поставщику о задержке поставки муки",
};

const EXPLAIN: Capability = {
  key: "explain",
  icon: <CalculateOutlinedIcon />,
  title: "Объяснить и посчитать",
  text: "Формулы Excel, расчёты, проверка логики, объяснение непонятного простыми словами.",
  example: "Как в Excel посчитать продажи по точке, если название записано по-разному?",
};

/** Какие разделы портала доступны чату у этого пользователя. */
export type PortalSections = {
  library: boolean;
  orders: boolean;
  reports: boolean;
};

type CapabilitiesProps = {
  sections: PortalSections;
  onExample: (text: string) => void;
};

/** Пустой чат: что ассистент умеет, с примером запроса, который подставляется в поле ввода. */
export default function Capabilities({ sections, onExample }: CapabilitiesProps) {
  const items = [
    FILES,
    ...(sections.library ? [LIBRARY] : []),
    ...(sections.reports ? [REPORTS] : []),
    ...(sections.orders ? [ORDERS] : []),
    WRITING,
    EXPLAIN,
  ];

  return (
    <div className={styles.messagesEmpty}>
      <div className={styles.capabilities}>
        <h3 className={styles.emptyTitle}>Чем помочь?</h3>

        <ul className={styles.capabilityGrid} data-count={items.length}>
          {items.map((item) => (
            <li key={item.key} className={styles.capability}>
              <span className={styles.capabilityIcon} aria-hidden="true">{item.icon}</span>
              <span className={styles.capabilityTitle}>{item.title}</span>
              <span className={styles.capabilityText}>{item.text}</span>
              <button type="button" className={styles.capabilityExample} onClick={() => onExample(item.example)}>
                {`«${item.example}»`}
              </button>
            </li>
          ))}
        </ul>

        <p className={styles.capabilityLimits}>
          Видит на портале только то, что открыто вам, и ничего не меняет. Может ошибаться, цифры перепроверяйте.
        </p>
      </div>
    </div>
  );
}
