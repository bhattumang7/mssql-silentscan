---
title: "ORDER BY Name Binds To Converted Alias - SilentScan rules"
description: "A bare name in ORDER BY is matched against the select list names before the FROM columns, so ORDER BY d sorts by the select alias d - here an expression of the column d that does not keep the column's order - the date or time column converted to text with a format that does not sort like the date (day or month first, month names, or the default text of DATETIME and SMALLDATETIME), a number converted to text, or a negation, a subtraction from a constant, a multiplication or division by a negative constant, or a multiplication by zero - and not by the column; the qualified name d sorts by the column."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Silently wrong results](../rules.md#wrong-results)

# ORDER BY Name Binds To Converted Alias

`silentscan/correctness/order-by-name-binds-to-converted-alias`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A bare name in ORDER BY is matched against the select list names before the FROM columns, so ORDER BY d sorts by the select alias d - here an expression of the column d that does not keep the column's order - the date or time column converted to text with a format that does not sort like the date (day or month first, month names, or the default text of DATETIME and SMALLDATETIME), a number converted to text, or a negation, a subtraction from a constant, a multiplication or division by a negative constant, or a multiplication by zero - and not by the column; the qualified name d sorts by the column. Oracle-confirmed on SQL Server 2022 and 2025: CONVERT(varchar(10), d, 103) AS d ... ORDER BY d returns 01/02/2024, 05/01/2024, 15/01/2024, 31/12/2023 where ORDER BY t.d returns 31/12/2023, 05/01/2024, 15/01/2024, 01/02/2024, CAST(n AS varchar(10)) AS n ... ORDER BY n returns 1, 10, 2, and -n AS n ... ORDER BY n returns -10, -2, -1, and TOP and OFFSET FETCH then pick other rows. Fires when a date column is converted to day-first text and sorted by its own name; a DATETIME column is cast to text without a style and sorted by its own name; a date column is formatted day-first with FORMAT and sorted by its own name; TOP with a descending bare name returns the rows of the text order; a numeric column is cast to text and sorted by its own name; a numeric column is negated and sorted by its own name. Never fires when a year-first fixed-width style sorts like the date; a qualified name sorts by the column; adding a constant or multiplying by a positive constant keeps the order of the column; an alias with another name is an explicit choice of the text; a DATE cast to text without a style is year-first; DISTINCT does not allow a qualified name.

In the `ORDER BY` of a query, a bare name is matched against the names of the select list first and only then against the columns of the `FROM` sources. When the select list holds `CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn`, `ORDER BY OrderedOn` therefore sorts by that text, `31/12/2023` before `05/01/2024` before `01/02/2024`, and not by the date column of the same name. With `TOP` or `OFFSET ... FETCH` the wrong rows are returned, and without them the result simply comes back in a wrong order, with no error.

The same happens whenever the select alias is an expression of the column that does not keep the column's order. `CAST(Quantity AS VARCHAR(10)) AS Quantity` sorts `1`, `10`, `2`, and `-Quantity AS Quantity` sorts the largest quantity first.

The rule reports a bare `ORDER BY` name that equals the alias of an expression of the column of that same name that does not keep its order: a number converted to text with `CAST` or `CONVERT`, a negation, a subtraction from a constant, a multiplication or division by a negative constant, or a multiplication by zero. Adding a constant, multiplying or dividing by a positive constant, and converting to a wider numeric type keep the order and are not reported. It also reports a `CAST`, `CONVERT` or `FORMAT` of a date or time column to text whose format does not sort like the date: day or month first styles such as 101 or 103, month name styles such as 0, 100, 106 and 109, and the default text of `DATETIME` and `SMALLDATETIME`. Year-first fixed-width styles (20, 21, 23, 25, 102, 111, 112, 120, 121, 126, 127) and the default text of `DATE`, `DATETIME2` and `DATETIMEOFFSET` sort like the date and are not reported. Queries with `DISTINCT` or `GROUP BY` are not reported, because a qualified column is not allowed there.

## How can I fix it?

Qualify the name with the table or alias in the `FROM` clause (`ORDER BY o.OrderedOn`) so it sorts by the column, or give the converted value another alias and keep sorting by the column.

### Order by a date that was converted to day-first text

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders (OrderId INT NOT NULL, OrderedOn DATE NOT NULL);
SELECT TOP (10) OrderId, CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn
FROM dbo.Orders
ORDER BY OrderedOn DESC;
```

ORDER BY OrderedOn sorts the dd/mm/yyyy text, so TOP (10) returns the orders with the largest day of month instead of the latest dates.

**Compliant solution**

```sql
SELECT TOP (10) OrderId, CONVERT(VARCHAR(10), OrderedOn, 103) AS OrderedOn
FROM dbo.Orders AS o
ORDER BY o.OrderedOn DESC;
```

The qualified name sorts by the date column, not by the converted text.

### Order by a number that was negated

**Noncompliant code example**

```sql
CREATE TABLE dbo.Lines (LineId INT NOT NULL, Quantity INT NOT NULL);
SELECT TOP (10) LineId, -Quantity AS Quantity
FROM dbo.Lines
ORDER BY Quantity;
```

ORDER BY Quantity sorts the negated values, so TOP (10) returns the lines with the largest quantities first.

**Compliant solution**

```sql
SELECT TOP (10) LineId, -Quantity AS Quantity
FROM dbo.Lines AS l
ORDER BY l.Quantity;
```

The qualified name sorts by the column, not by the negated alias.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
