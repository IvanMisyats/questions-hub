using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class CsvReaderTests
{
    [Fact]
    public void Read_PlainAndQuotedFields()
    {
        var rows = CsvReader.Read("a,b,c\r\n1,\"x, y\",\"say \"\"hi\"\"\"\r\n");

        rows.Should().HaveCount(2);
        rows[0].Should().Equal("a", "b", "c");
        rows[1].Should().Equal("1", "x, y", "say \"hi\"");
    }

    [Fact]
    public void Read_LineBreaksInsideQuotes_BecomeLf_WhateverTheirForm()
    {
        // Google ends records with CRLF but keeps bare LF and CR inside cells
        var rows = CsvReader.Read("\"one\r\ntwo\nthree\rfour\",x\r\nnext,y");

        rows.Should().HaveCount(2);
        rows[0].Should().Equal("one\ntwo\nthree\nfour", "x");
        rows[1].Should().Equal("next", "y");
    }

    [Fact]
    public void Read_AnyLineBreakOutsideQuotes_EndsARecord()
    {
        var rows = CsvReader.Read("a\nb\rc\r\nd");

        rows.Select(r => r[0]).Should().Equal("a", "b", "c", "d");
    }

    [Fact]
    public void Read_TrailingLineBreak_AddsNoEmptyRecord_AndBomIsSkipped()
    {
        var rows = CsvReader.Read("﻿a,b\r\n");

        rows.Should().ContainSingle().Which.Should().Equal("a", "b");
    }

    [Fact]
    public void Read_EmptyFieldsAndEmptyLines_AreKept()
    {
        var rows = CsvReader.Read(",,x\r\n\r\ny,");

        rows.Should().HaveCount(3);
        rows[0].Should().Equal("", "", "x");
        rows[1].Should().Equal("");
        rows[2].Should().Equal("y", "");
    }

    [Fact]
    public void Read_QuoteInsideUnquotedField_IsLiteral_AndUnterminatedQuoteEndsAtEof()
    {
        CsvReader.Read("ab\"c,d").Should().ContainSingle().Which.Should().Equal("ab\"c", "d");
        CsvReader.Read("\"open, never closed").Should().ContainSingle().Which.Should().Equal("open, never closed");
    }

    [Fact]
    public void Read_TooManyRows_Throws()
    {
        var text = string.Concat(Enumerable.Repeat("x\r\n", CsvReader.MaxRows + 1));

        FluentActions.Invoking(() => CsvReader.Read(text)).Should().Throw<ResultsLoadException>().WithMessage("*рядків*");
    }

    [Fact]
    public void Read_TooManyColumns_Throws()
    {
        var text = new string(',', CsvReader.MaxColumns);

        FluentActions.Invoking(() => CsvReader.Read(text)).Should().Throw<ResultsLoadException>().WithMessage("*стовпців*");
    }

    [Fact]
    public void Read_TooLongCell_Throws()
    {
        var text = "\"" + new string('x', CsvReader.MaxCellLength + 1) + "\"";

        FluentActions.Invoking(() => CsvReader.Read(text)).Should().Throw<ResultsLoadException>().WithMessage("*клітинку*");
    }

    [Fact]
    public void Read_RealExport_KeepsMultiLineQuestionInOneCell()
    {
        var rows = CsvReader.Read(ResultsFixtures.Read("shvager_osin2026_kolo1.csv"));

        rows[0][2].Should().Be("кільк. плюсів");
        rows[3][0].Should().Be("10");
        rows[3][1].Should().StartWith("10. У ЦІЄЇ ЖІНКИ").And.Contain("\nВідповідь: [Марія] Склодовська-Кюрі");
        rows.Should().OnlyContain(r => r.Count == rows[0].Count, "Google exports a rectangle");
    }
}
