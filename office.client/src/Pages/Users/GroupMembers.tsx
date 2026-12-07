import { useMemo, useState } from "react";
import { Link } from "react-router-dom";
import PeopleOutlineRoundedIcon from "@mui/icons-material/PeopleOutlineRounded";
import Button from "../../Components/Button/Button";
import Input from "../../Components/Input/Input";
import { includesNormalized } from "../../Components/GenericTable/searchUtils";
import { AccessEditorHeading } from "./AccessEditor";
import type { GroupMember } from "../../Interfaces/Users";
import styles from "./GroupMembers.module.css";

/** Длиннее этого список свёрнут и показывается с поиском. */
const COLLAPSE_AFTER = 10;

/** Кому выдана группа. Только просмотр: группы выдаются в карточке пользователя, там же проверяются конфликты ролей. */
export default function GroupMembers({ members }: { members: GroupMember[] }) {
  const collapsible = members.length > COLLAPSE_AFTER;
  const [expanded, setExpanded] = useState(false);
  const [query, setQuery] = useState("");

  const activeCount = members.filter((member) => member.active).length;
  // сервер уже сортирует, но неактивные должны оказаться внизу при любом порядке
  const visible = useMemo(
    () =>
      [...members]
        .sort((a, b) => Number(b.active) - Number(a.active))
        .filter((member) => !query || includesNormalized(member.fullName, query) || includesNormalized(member.position, query)),
    [members, query],
  );
  const open = !collapsible || expanded;

  return (
    <section className={styles.section}>
      <div className={styles.header}>
        <AccessEditorHeading
          icon={<PeopleOutlineRoundedIcon />}
          title={`Участники · ${activeCount}`}
          description="Выдаётся в карточке пользователя"
        />
        {collapsible && (
          <Button variant="ghost" size="sm" aria-expanded={expanded} onClick={() => setExpanded((value) => !value)}>
            <span>{expanded ? "Скрыть участников" : "Показать участников"}</span>
          </Button>
        )}
      </div>

      {members.length === 0 && <p className={styles.empty}>Группа никому не выдана</p>}

      {open && members.length > 0 && (
        <>
          {collapsible && (
            <Input label="Поиск участника" value={query} onChange={(event) => setQuery(event.target.value)} wrapperClassName={styles.search} />
          )}
          <ul className={styles.list} aria-label="Участники группы">
            {visible.map((member) => (
              <li key={member.id}>
                <Link to={`/Users/Edit/${member.id}`} className={styles.member} data-inactive={!member.active || undefined}>
                  <span className={styles.name}>{member.fullName}</span>
                  {member.position && <span className={styles.position}>{member.position}</span>}
                  {!member.active && <span className={styles.inactive}>неактивен</span>}
                </Link>
              </li>
            ))}
          </ul>
          {visible.length === 0 && <p className={styles.empty}>Никого не нашлось</p>}
        </>
      )}
    </section>
  );
}
