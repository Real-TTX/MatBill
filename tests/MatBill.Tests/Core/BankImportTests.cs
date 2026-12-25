using System.Text;
using MatBill.Core.Banking;
using MatBill.Data.Entities;
using MatBill.Services;

namespace MatBill.Tests.Core;

/// <summary>
/// The files of the banks as they are written: the headers follow the exports of each bank, every name and number in them is invented (published test IBANs). No booking gets
/// lost, none is named wrongly, and nothing of another account comes in.
/// </summary>
public sealed class BankImportTests
{
    private const string Own = "DE89370400440532013000";

    private const string Customer = "DE02120300000000202051";

    private const string Supplier = "DE75512108001245126199";

    /// <summary>Reads a file the way the import page does. Reading needs none of the services.</summary>
    private static ImportPreview Read(string text, string? iban = null, string? savedMapping = null)
        => new BankingService(null!, null!, null!, null!, TimeProvider.System).Read(Encoding.UTF8.GetBytes(text), new BankAccount { Name = "Test", Iban = iban, CsvMapping = savedMapping });

    private static string[] Problems(ImportPreview p) => [.. p.Problems.Select(x => string.Join(" ", x.Split(StatementProblem.Separator)))];

    // ------------------------------------------------------------------------------------------------ 1. the keys

    [Fact]
    public void Bookings_that_share_a_reference_have_keys_of_their_own()
    {
        var table = CsvStatement.Read("Buchungstag;Betrag;Name;Verwendungszweck;Kundenreferenz\n01.10.2026;50,00;Anna;Kurs;NOTPROVIDED\n01.10.2026;50,00;Bernd;Kurs;NOTPROVIDED\n02.10.2026;70,00;Carla;Kurs;SAMMLER\n03.10.2026;70,00;Carla;Kurs;SAMMLER\n");
        var lines = CsvStatement.Lines(table, CsvStatement.Guess(table), []);
        Assert.Equal(4, StatementDedup.Keys(lines).Distinct().Count());
    }

    [Fact]
    public void The_key_of_a_booking_does_not_depend_on_what_else_the_file_holds()
    {
        var anna = new StatementLine(new DateOnly(2026, 10, 1), null, 50m, "EUR", "Anna", null, "Kurs", "SAMMLER");
        var bernd = anna with { CounterpartyName = "Bernd" };
        Assert.Equal(StatementDedup.Keys([anna])[0], StatementDedup.Keys([bernd, anna])[1]);
        Assert.NotEqual(StatementDedup.Keys([anna])[0], StatementDedup.Keys([bernd])[0]);
    }

    [Theory]
    [InlineData("NOTPROVIDED")]
    [InlineData("nonref")]
    [InlineData("NICHT ANGEGEBEN")]
    [InlineData("N/A")]
    [InlineData(" - ")]
    public void A_placeholder_is_no_reference(string said)
    {
        var line = new StatementLine(new DateOnly(2026, 10, 1), null, 50m, "EUR", "Anna", null, "Kurs");
        Assert.Equal(StatementDedup.Keys([line]), StatementDedup.Keys([line with { Reference = said }]));
    }

    private static readonly StatementLine Anna = new(new DateOnly(2026, 10, 1), null, 50m, "EUR", "Anna", null, "Kurs", "4711");

    private static StoredBooking Stored(StatementLine l, string key) => new(key, l.BookingDate, l.Amount, l.CounterpartyName, l.CounterpartyIban, l.Purpose, l.BatchTotal, l.EndToEndId);

    private static ComparedLine Compared(StatementLine line, params StoredBooking[] stored) => Assert.Single(StatementDedup.Compare([line], stored));

    [Fact]
    public void What_an_earlier_version_stored_is_known_by_its_content()
    {
        var before = Stored(Anna, "ref:4711");
        Assert.True(Compared(Anna, before).IsKnown);
        Assert.False(Compared(Anna with { CounterpartyName = "Bernd" }, before).IsKnown);

        // one stored booking stands for one line only
        Assert.Equal([true, false], StatementDedup.Compare([Anna, Anna], [before]).Select(c => c.IsKnown));
        var now = StatementDedup.Keys([Anna, Anna]);
        Assert.Equal([true, true], StatementDedup.Compare([Anna, Anna], [Stored(Anna, now[0]), Stored(Anna, now[1])]).Select(c => c.IsKnown));
        Assert.Equal([true, true], StatementDedup.Compare([Anna, Anna], [before, Stored(Anna, now[0])]).Select(c => c.IsKnown));
    }

    [Fact]
    public void A_new_booking_never_gets_a_key_that_is_taken()
    {
        var stored = Stored(Anna, StatementDedup.Keys([Anna, Anna])[1]); // the first of two was deleted
        var compared = StatementDedup.Compare([Anna, Anna], [stored]);
        Assert.Single(compared, c => c.IsKnown);
        Assert.DoesNotContain(compared, c => !c.IsKnown && c.Key == stored.ImportKey);
    }

    [Fact]
    public void The_id_of_the_bank_is_enough_on_the_same_day_and_a_column_of_a_file_is_not()
    {
        var stored = Stored(Anna, "ref:4711");
        var renamed = Anna with { CounterpartyName = "Anna Berg", Purpose = "Kurs Oktober" };
        Assert.True(Compared(renamed with { ReferenceIsOwn = true }, stored).IsKnown);
        var column = Compared(renamed, stored);
        Assert.False(column.IsKnown);
        Assert.True(column.MaybeTwice);
        Assert.False(Compared(renamed with { ReferenceIsOwn = true, Amount = 51m }, stored).IsKnown);
    }

    [Fact]
    public void The_same_money_in_other_words_is_new_with_a_hint()
    {
        var line = Anna with { Reference = null };
        var stored = Stored(line with { Purpose = "Kurs Oktober" }, "fp:0:1");
        Assert.True(Compared(line, stored).MaybeTwice);
        Assert.False(Compared(line with { Amount = 49m }, stored).MaybeTwice);
        Assert.False(Compared(line with { BookingDate = line.BookingDate.AddDays(1) }, stored).MaybeTwice);

        // a booking that is known already explains nothing else
        Assert.False(StatementDedup.Compare([line, line with { CounterpartyName = "Bernd" }], [Stored(line, StatementDedup.Keys([line])[0])])[1].MaybeTwice);
    }

    [Fact]
    public void A_batch_and_its_parts_are_the_same_money()
    {
        var whole = new StatementLine(Anna.BookingDate, null, -220m, "EUR", null, null, "Sammler");
        var part = whole with { Amount = -100m, CounterpartyName = "A", BatchTotal = -220m };
        Assert.True(Compared(part, Stored(whole, "fp:0:1")).MaybeTwice);
        Assert.True(Compared(whole, Stored(part, "fp:0:1")).MaybeTwice);
    }

    [Fact]
    public void A_booking_that_went_into_another_account_is_named()
    {
        var compared = Assert.Single(StatementDedup.Compare([Anna], [], [Stored(Anna, "ref:4711")]));
        Assert.False(compared.IsKnown);
        Assert.True(compared.MaybeTwice);
    }

    private static List<StatementLine> Swift(params string[] infos)
        => Read(":20:A\n:25:X\n" + string.Concat(infos.Select(i => $":61:2610151015C238,00NTRFNONREF\n:86:{i}\n")) + ":62F:C261015EUR238,00\n").Lines;

    [Theory]
    [InlineData("166?00GUTSCHR. UEBERWEISUNG?20EREF+NOTPROVIDED?21SVWZ+Rechnung RE-2026-0004 Danke?32Studio Nord GmbH", "Rechnung RE-2026-0004 Danke", null)]
    [InlineData("166?00GUTSCHRIFT?20EREF+ABC?21KREF+NONREF?22SVWZ+Rechnung RE-2026-?230004?32Studio Nord GmbH", "Rechnung RE-2026-0004", "ABC")]
    [InlineData("166?20EREF+TK-554210?21MREF+M-ABC?22CRED+DE00ZZZ?23SVWZ+Zwei?24teilig?60er Text", "Zweiteiliger Text", "TK-554210")]
    [InlineData("EREF+NOTPROVIDED\nSVWZ+Rechnung RE-2026-\n0004", "Rechnung RE-2026-0004", null)]
    public void The_purpose_of_MT940_stays_whatever_stands_before_it(string field, string purpose, string? endToEnd)
    {
        var line = Assert.Single(Swift(field));
        Assert.Equal((purpose, endToEnd), (line.Purpose, line.EndToEndId));
    }

    [Fact]
    public void What_was_stored_of_MT940_without_its_purpose_is_known()
    {
        static string Payment(string before, string number) => $"166?20{before}?21SVWZ+Rechnung {number}?32Studio Nord GmbH";
        static StoredBooking[] Before(IEnumerable<StatementLine> lines) => [.. lines.Select((l, i) => Stored(l.Earlier[0][0], $"fp:{l.Earlier[0][0].Fingerprint()}:{i + 1}"))];
        static bool[] Known(List<StatementLine> file, StoredBooking[] stored) => [.. StatementDedup.Compare(file, stored).Select(c => c.IsKnown)];

        // the end-to-end id swallowed the purpose: it still says which payment was stored
        var both = Swift(Payment("EREF+NOTPROVIDED", "RE-2026-0004"), Payment("EREF+NOTPROVIDED", "RE-2026-0005"));
        Assert.Equal((null, "NOTPROVIDEDSVWZ+Rechnung RE-2026-0004"), (both[0].Earlier[0][0].Purpose, both[0].Earlier[0][0].EndToEndId));
        Assert.NotEqual(both[0].Fingerprint(), both[1].Fingerprint());
        Assert.Equal([true, true], Known(both, Before(both)));
        Assert.Equal([true, false], Known(both, Before(both[..1])));
        Assert.Equal([false, true], Known(both, Before(both[1..])));
        Assert.Equal([false], Known(both[1..], Before(both[..1])));

        // nothing says which one was stored: one is known, the other waits for a person
        both = Swift(Payment("MREF+ABC", "RE-2026-0004"), Payment("MREF+ABC", "RE-2026-0005"));
        Assert.Equal([true, true], Known(both, Before(both)));
        Assert.Equal([(true, false), (false, true)], StatementDedup.Compare(both, Before(both[..1])).Select(c => (c.IsKnown, c.MaybeTwice)));
    }

    [Fact]
    public void A_purpose_of_MT940_that_was_read_right_before_has_no_other_reading()
        => Assert.Empty(Assert.Single(Swift("166?20EREF+TK-554210?21SVWZ+Rechnung 4?22711?32Studio Nord GmbH")).Earlier);

    // ------------------------------------------------------------------------------------------------ 2. and 3. the other side

    private const string Commerzbank = $"""
        Buchungstag;Wertstellung;Umsatzart;Buchungstext;Betrag;Währung;IBAN Kontoinhaber;Kategorie
        15.10.2026;15.10.2026;Gutschrift;Studio Nord GmbH Rechnung RE-2026-0004;238,00;EUR;{Own};Einnahmen
        14.10.2026;14.10.2026;Lastschrift;Funknetz Musterland GmbH Beitrag;-59,95;EUR;{Own};Kommunikation
        """;

    private const string CommerzbankBefore = $"""
        Buchungstag;Wertstellung;Umsatzart;Buchungstext;Betrag;Währung;Auftraggeberkonto;Bankleitzahl Auftraggeberkonto;IBAN Auftraggeberkonto;Kategorie
        15.10.2026;15.10.2026;Gutschrift;Studio Nord GmbH Rechnung RE-2026-0004;238,00;EUR;532013000;37040044;{Own};
        14.10.2026;14.10.2026;Lastschrift;Funknetz Musterland GmbH Beitrag;-59,95;EUR;532013000;37040044;{Own};
        """;

    private const string Dkb = $"""
        "Girokonto";"{Own}"
        "Kontostand vom 17.10.2026:";"1.234,56 €"
        ""
        "Buchungsdatum";"Wertstellung";"Status";"Zahlungspflichtige*r";"Zahlungsempfänger*in";"Verwendungszweck";"Umsatztyp";"IBAN";"Betrag (€)";"Gläubiger-ID";"Mandatsreferenz";"Kundenreferenz"
        "15.10.26";"15.10.26";"Gebucht";"Studio Nord GmbH";"Klangwerk HiFi GmbH";"Rechnung RE-2026-0004";"Eingang";"{Customer}";"238";"";"";""
        "14.10.26";"14.10.26";"Gebucht";"Klangwerk HiFi GmbH";"Funknetz Musterland GmbH";"Beitrag";"Ausgang";"{Supplier}";"-59,95";"";"";""
        """;

    private const string PostbankBefore = $"""
        Umsatzauskunft
        Name;Klangwerk HiFi GmbH
        IBAN;{Own}

        Buchungsdatum;Wertstellung;Umsatzart;Buchungsdetails;Auftraggeber;Empfänger;Betrag (€);Saldo (€)
        15.10.2026;15.10.2026;Gutschrift;Rechnung RE-2026-0004;Studio Nord GmbH;Klangwerk HiFi GmbH;238,00 €;1.000,00 €
        14.10.2026;14.10.2026;Lastschrift;Beitrag;Klangwerk HiFi GmbH;Funknetz Musterland GmbH;-59,95 €;762,00 €
        """;

    [Theory]
    [InlineData("Commerzbank", Commerzbank, false, false)]
    [InlineData("Commerzbank before", CommerzbankBefore, false, false)]
    [InlineData("DKB", Dkb, true, true)]
    [InlineData("Postbank before", PostbankBefore, true, false)]
    public void An_export_names_the_other_side_and_never_the_account_itself(string bank, string text, bool names, bool ibans)
    {
        foreach (var account in new[] { Own, null })
        {
            var file = Read(text, account);
            Assert.True(file.Problems.Count == 0, bank + ": " + string.Join(", ", Problems(file)));
            Assert.Equal([238m, -59.95m], file.Lines.Select(l => l.Amount));
            Assert.Equal(names ? ["Studio Nord GmbH", "Funknetz Musterland GmbH"] : [null, null], file.Lines.Select(l => l.CounterpartyName));
            Assert.Equal(ibans ? [Customer, Supplier] : [null, null], file.Lines.Select(l => l.CounterpartyIban));
        }
    }

    [Theory]
    [InlineData(Commerzbank, """{"bookingDate":0,"valueDate":1,"amount":4,"iban":6,"purpose":[3],"currency":5}""")]
    [InlineData(Dkb, """{"bookingDate":0,"valueDate":1,"amount":8,"name":4,"iban":7,"purpose":[5],"status":2}""")]
    public void The_columns_an_earlier_version_kept_at_the_account_are_put_right(string text, string mapping)
    {
        var headers = string.Join(",", CsvStatement.Read(text).Headers.Select(h => "\"" + h + "\""));
        var lines = Read(text, Own, $$"""{"headers":[{{headers}}],"mapping":{{mapping}}}""").Lines;
        Assert.Equal(2, lines.Count);
        Assert.DoesNotContain(lines, l => l.CounterpartyIban == Own || l.CounterpartyName == "Klangwerk HiFi GmbH");
    }

    [Fact]
    public void The_own_iban_is_nobody_else_in_a_column_that_is_just_called_iban()
        => Assert.Equal([null, Customer], Read($"Buchungstag;Betrag;IBAN\n15.10.2026;1,00;{Own}\n15.10.2026;1,00;{Customer}\n", Own).Lines.Select(l => l.CounterpartyIban));

    // ------------------------------------------------------------------------------------------------ 4. whose bookings

    private static string Swift(params (string Id, string Amount)[] statements)
        => string.Concat(statements.Select(s => $":20:A\n:25:{s.Id}\n:61:2610151015C{s.Amount}NTRF\n:62F:C261015EUR{s.Amount}\n-\n"));

    private static string Camt(params (string Iban, string Amount)[] statements)
        => "<Document xmlns=\"camt.053\"><BkToCstmrStmt>" + string.Concat(statements.Select(s =>
            $"<Stmt><Acct><Id><IBAN>{s.Iban}</IBAN></Id></Acct><Ntry><Amt Ccy=\"EUR\">{s.Amount}</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>2026-10-15</Dt></BookgDt></Ntry></Stmt>"))
            + "</BkToCstmrStmt></Document>";

    [Fact]
    public void Of_a_file_with_several_accounts_only_the_chosen_one_is_read()
    {
        Assert.Equal(1m, Assert.Single(Read(Swift((Own, "1,00"), (Customer, "2,00")), Own).Lines).Amount);
        Assert.Equal(2m, Assert.Single(Read(Swift((Own, "1,00"), (Customer, "2,00")), Customer).Lines).Amount);
        Assert.Equal(1m, Assert.Single(Read(Swift(("37040044/532013000EUR", "1,00"), ("37040044/999999", "2,00")), Own).Lines).Amount);
        Assert.Equal(1m, Assert.Single(Read(Camt((Own, "1.00"), (Customer, "2.00")), Own).Lines).Amount);
        Assert.Equal(1m, Assert.Single(Read($"Auftragskonto;Buchungstag;Name;Betrag\n{Own};15.10.2026;A;1,00\n{Customer};15.10.2026;B;2,00\n", Own).Lines).Amount);
    }

    // ------------------------------------------------------------------------------------------------ 5. nothing vanishes

    [Fact]
    public void A_row_that_cannot_be_read_is_named_with_the_line_of_the_file()
    {
        var file = Read("Konto;Test\n\nBuchungstag;Name;Verwendungszweck;Soll;Haben\n01.10.2026;A;\"zwei\nZeilen\";;1,00\n;B;ohne Tag;;2,00\n03.10.2026;C;ohne Betrag;;\n04.10.2026;D\n05.10.2026;E;unlesbar;abc;\n06.10.2026;F;gut;;6,00\n");
        Assert.Equal([1m, 6m], file.Lines.Select(l => l.Amount));
        Assert.Equal(["6", "7", "8", "9"], file.Problems.Select(p => StatementProblem.Split(p).Arguments[0]));
        Assert.Contains("abc", file.Problems[3], StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_date_that_is_none_is_missing_and_30_February_is_the_end_of_the_month()
    {
        var file = Read("Buchungstag;Wertstellung;Betrag\n02.03.2026;abc;1,00\n02.03.2026;30.02.2026;2,00\n02.03.2026;;4,00\n");
        Assert.Empty(file.Problems);
        Assert.Equal([null, new DateOnly(2026, 2, 28), null], file.Lines.Select(l => l.ValueDate));
    }

    [Fact]
    public void An_mt940_booking_with_the_value_date_30_February_stays_and_an_unreadable_one_is_named()
    {
        var file = Read($":20:A\n:25:{Own}\n:60F:C260227EUR0,00\n:61:2602300302C10,00NTRFNONREF\n:86:Zins\n:61:2613010101C1,00NTRF\n:86:zweite\nZeile\n:61:260301C1.00NTRF\n:62F:C260302EUR10,00\n");
        var line = Assert.Single(file.Lines);
        Assert.Equal((10m, new DateOnly(2026, 3, 2), new DateOnly(2026, 2, 28)), (line.Amount, line.BookingDate, line.ValueDate!.Value));
        Assert.Equal(["6", "9"], file.Problems.Select(p => StatementProblem.Split(p).Arguments[0]));
    }

    [Fact]
    public void A_booked_entry_of_camt_without_a_day_or_an_amount_is_named()
    {
        static string Entry(string day, string amount) => $"<Ntry><Amt Ccy=\"EUR\">{amount}</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts>BOOK</Sts>{day}</Ntry>\n";
        var file = Read("<Document xmlns=\"camt.053\"><BkToCstmrStmt><Stmt>\n" + Entry("<BookgDt><Dt>2026-10-15</Dt></BookgDt><ValDt><Dt>2026-02-30</Dt></ValDt>", "1.00")
            + Entry("<BookgDt><Dt>morgen</Dt></BookgDt>", "2.00") + Entry("<BookgDt><Dt>2026-10-15</Dt></BookgDt>", "drei") + Entry("", "4.00") + "</Stmt></BkToCstmrStmt></Document>");
        Assert.Equal(new DateOnly(2026, 2, 28), Assert.Single(file.Lines).ValueDate);
        Assert.Equal(["3", "4", "5"], file.Problems.Select(p => StatementProblem.Split(p).Arguments[0]));
    }

    // ------------------------------------------------------------------------------------------------ 6. balance, batch, currency

    [Fact]
    public void An_overdrawn_balance_of_camt_is_below_zero()
    {
        const string text = "<Document xmlns=\"camt.053\"><BkToCstmrStmt><Stmt><Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy=\"EUR\">250.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Dt><Dt>2026-10-17</Dt></Dt></Bal></Stmt></BkToCstmrStmt></Document>";
        Assert.Equal(-250m, Read(text).Info.Balance);
    }

    [Fact]
    public void A_batch_is_split_only_when_its_parts_are_its_amount()
    {
        static string Tx(string amount) => $"<TxDtls><Amt Ccy=\"EUR\">{amount}</Amt><RltdPties><Cdtr><Nm>Wer {amount}</Nm></Cdtr></RltdPties></TxDtls>";
        static string Entry(string amount, string parts) =>
            $"<Ntry><Amt Ccy=\"EUR\">{amount}</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>2026-10-15</Dt></BookgDt><AddtlNtryInf>Sammler</AddtlNtryInf><NtryDtls>{parts}</NtryDtls></Ntry>";
        var lines = Read("<Document xmlns=\"camt.053\"><BkToCstmrStmt><Stmt>" + Entry("300.00", Tx("100.00") + Tx("200.00")) + Entry("500.00", Tx("100.00") + Tx("120.00")) + "</Stmt></BkToCstmrStmt></Document>").Lines;
        Assert.Equal([-100m, -200m, -500m], lines.Select(l => l.Amount));
        Assert.Null(lines[2].CounterpartyName); // it is not the payment to one of them
        Assert.Equal("Sammler", lines[2].Purpose);
    }

    [Fact]
    public void The_currency_of_mt940_is_the_one_of_its_balance()
        => Assert.Equal("USD", Assert.Single(Read(":20:A\n:25:X\n:60F:C261014USD0,00\n:61:2610151015C1,00NTRF\n:62F:C261015USD1,00\n").Lines).Currency);

    // ------------------------------------------------------------------------------------------------ 7. when in doubt it is a suggestion

    private static readonly DateOnly Day = new(2026, 10, 15);

    private static OpenItem Item(string? number, DateOnly? date = null) => new(1, "invoice", number, 100m, "Studio Nord GmbH", date ?? Day.AddDays(-10));

    /// <summary>The amount and the name are right and nothing else is open: only the purpose decides.</summary>
    private static bool Booked(string? purpose, OpenItem item) => PaymentMatcher.Auto(PaymentMatcher.Candidates(new PaymentInfo(100m, Day, "Studio Nord GmbH", null, purpose), [item])) is not null;

    [Theory]
    [InlineData("Danke", true)]
    [InlineData(null, true)]
    [InlineData("Rechnung RE-2026-0042", true)]
    [InlineData("re 2026 0042 vom 03.10.2026, Kundennummer 10815", true)]
    [InlineData("2026/0042", true)]
    [InlineData("Rechnung RE-2026-0042 / 100,00 EUR", true)]
    [InlineData("RE-2026-0042, Auftrag AU-2026-0017", true)]
    [InlineData("RE-2026-0042 20261003123456", true)]
    [InlineData("Rechnung vom 03.10.2026, Kd.-Nr. 10815", true)]
    [InlineData("Miete Oktober 2026 100,00", true)]
    [InlineData("Rechnung RE-2026-0041", false)]
    [InlineData("RE 2026/0041", false)]
    [InlineData("RE-2026-00421", false)]
    [InlineData("RE-2026-0041 und RE-2026-0042", false)]
    [InlineData("RE-2026-0042 + 0043", false)]
    [InlineData("Rechnung Nr. 41", false)]
    [InlineData("Rg.Nr. 4711", false)]
    [InlineData("Rechnung vom 03.10.2026 Nr. 2026-0041", false)]
    [InlineData("Danke, 2026-0041", false)]
    public void A_purpose_that_names_another_invoice_is_not_booked_by_itself(string? purpose, bool booked) => Assert.Equal(booked, Booked(purpose, Item("RE-2026-0042")));

    [Theory]
    [InlineData("10042", "Rechnung 10042 vom 03.10.2026", true)]
    [InlineData("10042", "10041", false)]
    [InlineData("HV-1", "Rechnung HV-1 Danke", true)]
    [InlineData("HV-1", "Rechnung HV-2", false)]
    [InlineData("42/2026", "Rechnung 42/2026", true)]
    [InlineData("42/2026", "41/2026", false)]
    [InlineData("INV-26-0042", "26-0041", false)]
    [InlineData(null, "Danke", true)]
    [InlineData(null, "Rechnung 4711", false)]
    public void Other_kinds_of_numbers_are_told_apart_too(string? number, string purpose, bool booked) => Assert.Equal(booked, Booked(purpose, Item(number)));

    [Fact]
    public void Money_that_came_before_the_document_needs_its_number()
    {
        Assert.False(Booked("Danke", Item("RE-2026-0042", Day.AddDays(1))));
        Assert.True(Booked("Rechnung RE-2026-0042", Item("RE-2026-0042", Day.AddDays(1))));
        Assert.True(Booked("Danke", Item("RE-2026-0042", Day)));
    }

    [Fact]
    public void A_long_purpose_is_searched_in_time()
    {
        foreach (var part in new[] { "re ", "0", "2026-", "rechnung nr. ", "Kundennr. 10815re ", ", und ", "a1 ", "      " })
        {
            Assert.True(Booked("RE-2026-0042 Danke " + string.Concat(Enumerable.Repeat(part, 2000 / part.Length)) + "Ende", Item("RE-2026-0042")));
        }
    }

}
