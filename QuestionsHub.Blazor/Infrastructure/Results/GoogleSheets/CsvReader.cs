using System.Text;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>
/// RFC 4180 CSV reader for Google Sheets exports: quoted fields, <c>""</c> escapes, and line breaks inside quoted
/// cells. Google ends records with CRLF but keeps bare LF/CR inside cells, so outside quotes any of CRLF, LF, CR
/// ends a record, and inside quotes each of them becomes <c>\n</c>. The input is untrusted: rows, columns and
/// cell length are capped.
/// </summary>
public static class CsvReader
{
    public const int MaxRows = 2_000;
    public const int MaxColumns = 500;
    public const int MaxCellLength = 20_000;

    public static List<List<string>> Read(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;
        var i = text.Length > 0 && text[0] == '﻿' ? 1 : 0;

        void EndField()
        {
            if (row.Count >= MaxColumns)
            {
                throw new ResultsLoadException($"Таблиця завелика: понад {MaxColumns} стовпців.");
            }

            row.Add(field.ToString());
            field.Clear();
            fieldStarted = false;
        }

        void EndRow()
        {
            EndField();
            if (rows.Count >= MaxRows)
            {
                throw new ResultsLoadException($"Таблиця завелика: понад {MaxRows} рядків.");
            }

            rows.Add(row);
            row = [];
        }

        void Append(char c)
        {
            if (field.Length >= MaxCellLength)
            {
                throw new ResultsLoadException($"Таблиця містить задовгу клітинку (понад {MaxCellLength} символів).");
            }

            field.Append(c);
        }

        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else if (c == '\r')
                {
                    Append('\n');
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"' when !fieldStarted:
                    inQuotes = true;
                    fieldStarted = true;
                    break;
                case ',':
                    EndField();
                    break;
                case '\r':
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    EndRow();
                    break;
                case '\n':
                    EndRow();
                    break;
                default:
                    // A quote inside an unquoted field is kept literally (lenient, like spreadsheet apps)
                    fieldStarted = true;
                    Append(c);
                    break;
            }
        }

        // The last record has no terminator; a trailing line break leaves nothing pending
        if (fieldStarted || field.Length > 0 || row.Count > 0)
        {
            EndRow();
        }

        return rows;
    }
}
