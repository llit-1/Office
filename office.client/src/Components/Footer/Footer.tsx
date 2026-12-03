import { useSelector } from "react-redux";
import type { RootState } from "../../Store";

/** Версия портала слева, вошедший пользователь справа: за одним компьютером работают разные люди. */
export default function Footer() {
  const fullName = useSelector((state: RootState) => state.auth.fullName)?.trim();

  return (
    <footer className="main_footer">
      <span>{import.meta.env.VITE_VERSION}</span>
      {fullName && (
        <span className="main_footer_user" title={fullName}>
          {fullName}
        </span>
      )}
    </footer>
  );
}
