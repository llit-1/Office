-- Группа «Карамель» целиком переезжает из «Ежедневный заказ (завтра)» (правило 2) в еженедельный (правило 5).
-- Уже оформленные заказы не трогаются: их строки ссылаются на Id позиции, а он не меняется.
-- Запуск: sqlcmd -S "RKSQL.shzhleb.ru\SQL2019" -d RKNET -U ... -P ... -C -I -f i:65001,o:65001 -i <путь к файлу>
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @FromRule int = 2, @ToRule int = 5;
DECLARE @GroupId int = (SELECT Id FROM OfficeOrderGroup WHERE Name = N'Карамель');

-- что куда переносим: проверьте названия правил перед запуском
SELECT Id, Name FROM OfficeOrderRules WHERE Id IN (@FromRule, @ToRule);

IF @GroupId IS NULL
    THROW 50001, N'Группа «Карамель» не найдена.', 1;

SELECT i.Id, i.Rkcode, i.Name, i.Step, i.Actual
FROM OfficeOrderItem i
WHERE i.[Group] = @GroupId AND i.[Rule] = @FromRule
ORDER BY i.Name;

-- тот же артикул уже есть в еженедельном — в каталоге вышел бы дубль
IF EXISTS (
    SELECT 1
    FROM OfficeOrderItem i
    JOIN OfficeOrderItem w ON w.Rkcode = i.Rkcode AND w.[Rule] = @ToRule
    WHERE i.[Group] = @GroupId AND i.[Rule] = @FromRule)
BEGIN
    SELECT i.Id, i.Rkcode, i.Name, w.Id AS WeeklyId, w.Name AS WeeklyName, w.Actual AS WeeklyActual
    FROM OfficeOrderItem i
    JOIN OfficeOrderItem w ON w.Rkcode = i.Rkcode AND w.[Rule] = @ToRule
    WHERE i.[Group] = @GroupId AND i.[Rule] = @FromRule;
    THROW 50002, N'Часть позиций «Карамели» уже есть в еженедельном заказе, перенос остановлен.', 1;
END;

BEGIN TRANSACTION;

UPDATE OfficeOrderItem
SET [Rule] = @ToRule
WHERE [Group] = @GroupId AND [Rule] = @FromRule;

SELECT @@ROWCOUNT AS Moved;

COMMIT;
