/**
 * Дата для ячейки Excel. Excel хранит дату без часового пояса, а write-excel-file считает её через getTime(),
 * то есть по UTC: без пересчёта московское время уезжает на три часа назад, а полночь становится вчерашним днём.
 */
export function toExcelDate(date: Date): Date {
  return new Date(
    Date.UTC(date.getFullYear(), date.getMonth(), date.getDate(), date.getHours(), date.getMinutes(), date.getSeconds(), date.getMilliseconds()),
  );
}
