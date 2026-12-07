import { useEffect } from "react";
import StudyMenuContent from "./components/StudyMenuContent";
import styles from "./StudyMenu.module.css";

/**
 * Публичное учебное меню для QR-кодов на точках: без входа, без шапки и бокового меню портала.
 * Открывается и у вошедших пользователей, поэтому ничего не берёт из сессии.
 */
export default function StudyMenuPublic() {
  useEffect(() => {
    const previousTitle = document.title;
    document.title = "Учебное меню";
    return () => {
      document.title = previousTitle;
    };
  }, []);

  return (
    <div className={styles.publicPage}>
      <header className={styles.publicHeader}>
        <h1 className={styles.publicTitle}>Учебное меню</h1>
      </header>
      <main className={styles.publicMain}>
        <StudyMenuContent />
      </main>
    </div>
  );
}
