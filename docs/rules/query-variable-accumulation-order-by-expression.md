---
title: "Variable Accumulation ORDER BY Expression - SilentScan rules"
description: "A SELECT over one table assigns a variable from an expression that reads the same variable (SELECT @v = @v + col FROM t ORDER BY expr) and its first ORDER BY item is an expression the engine cannot map back to an input column: a function of a column, a division or modulo, a constant minus a column, an operation between two columns, a string concatenation, a multiplication by zero or a negative constant, a unary minus, or a CASE-style expression."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Query anti-patterns](../rules.md#query-patterns)

# Variable Accumulation ORDER BY Expression

`silentscan/query/variable-accumulation-order-by-expression`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A SELECT over one table assigns a variable from an expression that reads the same variable (SELECT @v = @v + col FROM t ORDER BY expr) and its first ORDER BY item is an expression the engine cannot map back to an input column: a function of a column, a division or modulo, a constant minus a column, an operation between two columns, a string concatenation, a multiplication by zero or a negative constant, a unary minus, or a CASE-style expression. The engine places the ORDER BY expression in the same compute scalar as the assignment and cannot push a sort on it below that compute scalar, so the Sort runs after every row has been assigned: every row sees the variable's starting value and only the last sorted row's contribution survives, with no error. A plain column, or an addition, subtraction or multiplication of a column by a positive constant, is mapped back to the column and accumulates every row in sorted order. Fires when ORDER BY applies a scalar function to a column; ORDER BY divides a column or takes its modulo; ORDER BY subtracts a column from a constant; ORDER BY adds, subtracts or multiplies two columns; ORDER BY concatenates string operands; ORDER BY multiplies a column by zero or a negative constant; ORDER BY negates a column; ORDER BY is a CASE expression. Never fires when ordering by a plain column keeps the assignment above the Sort; adding, subtracting or multiplying a column by a positive constant is mapped back to the column; a conversion the engine treats as safe is mapped back to the column; an assignment that does not read the variable gives the same value either way; a column plus zero is mapped back to the column; parentheses around a mapped shape do not change the mapping; ISNULL over a column that cannot be NULL is reduced to the column; a column times a positive constant is mapped back to the column; a conversion of an integer column to float is a safe conversion and is mapped back to the column.

A SELECT that assigns a variable from an expression that reads the same variable, such as SELECT @list = @list + name FROM t ORDER BY name, builds its value one row at a time in the order of the ORDER BY. SQL Server does not document this pattern as supported, but it works as expected when the ORDER BY is a plain column: the plan sorts the rows first and the assignment runs on the sorted rows.

When the ORDER BY is an expression, the engine adds the expression to the same compute scalar that holds the assignment. It can move the Sort below that compute scalar only when it can map the sort key back to an input column, and it can do that for a small set of shapes: a column, a column plus, minus or times a positive constant, and a lossless conversion of a column. For anything else, such as UPPER(name), a division or modulo, a constant minus a column, an operation between two columns, a concatenation of strings, a multiplication by zero or a negative constant, a unary minus or a CASE expression, the Sort stays above the compute scalar. The assignment is then computed for every row before the sort, every row sees the variable's starting value, and the variable ends up holding only the last sorted row's contribution. No error or warning is raised, and the result looks plausible.

The rule fires only on a SELECT over one ordinary table, without TOP, DISTINCT, GROUP BY, window functions or subqueries, where no WHERE condition refers to the ordered column and the table has no computed column that an index could serve the order from.

## How can I fix it?

Order by a plain column, or compute the ordering value in a derived table first and accumulate from its sorted output, or avoid the row-by-row assignment: STRING\_AGG with WITHIN GROUP (ORDER BY ...) builds an ordered list with a documented guarantee.

### Building a list in the order of an expression

**Noncompliant code example**

```sql
CREATE TABLE dbo.Tag (TagId INT NOT NULL PRIMARY KEY, Name VARCHAR(20) NOT NULL);

DECLARE @list VARCHAR(200) = '';
SELECT @list = @list + Name
FROM dbo.Tag
ORDER BY UPPER(Name);
```

The ORDER BY expression UPPER(Name) cannot be mapped back to the column, so the Sort runs after the assignment: @list ends up holding only the last name, not the concatenation of all of them.

**Compliant solution**

```sql
DECLARE @list VARCHAR(200);
SELECT @list = STRING_AGG(Name, '') WITHIN GROUP (ORDER BY UPPER(Name))
FROM dbo.Tag;
```

STRING\_AGG with WITHIN GROUP states the order as part of the aggregate, so every row contributes in the order requested.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
