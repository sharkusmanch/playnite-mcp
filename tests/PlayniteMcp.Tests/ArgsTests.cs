using System;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class ArgsTests
    {
        private static JObject A(string value) => Json.Parse("{'x':" + value + "}");

        private static void Fails(TestDelegate call, string message) =>
            Assert.That(Assert.Throws<McpToolException>(call).Message, Is.EqualTo(message));

        [Test]
        public void MissingAndNull_AreBothAbsent()
        {
            foreach (var args in new[] { new JObject(), A("null") })
            {
                Assert.That(Args.String(args, "x"), Is.Null);
                Assert.That(Args.Bool(args, "x"), Is.Null);
                Assert.That(Args.Number(args, "x"), Is.Null);
                Assert.That(Args.Int(args, "x", 5, 10, 20), Is.EqualTo(5));
                Assert.That(Args.StringList(args, "x"), Is.Null);
                Assert.That(Args.Date(args, "x"), Is.Null);
                Assert.That(Args.Enum(args, "x", new[] { "a" }, "dflt"), Is.EqualTo("dflt"));
            }
        }

        [TestCase("'  hi there '", "hi there")]
        [TestCase("'   '", null)]
        [TestCase("''", null)]
        public void String_IsTrimmedAndBlankIsAbsent(string value, string expected) =>
            Assert.That(Args.String(A(value), "x"), Is.EqualTo(expected));

        [TestCase("5")]
        [TestCase("true")]
        [TestCase("['a']")]
        public void String_RejectsOtherTypes(string value) => Fails(() => Args.String(A(value), "x"), "'x' must be a string.");

        [Test]
        public void Bool_ReadsBothValues()
        {
            Assert.That(Args.Bool(A("true"), "x"), Is.True);
            Assert.That(Args.Bool(A("false"), "x"), Is.False);
        }

        [TestCase("'true'")]
        [TestCase("1")]
        public void Bool_RejectsOtherTypes(string value) => Fails(() => Args.Bool(A(value), "x"), "'x' must be true or false.");

        [TestCase("2", 2.0)]
        [TestCase("2.5", 2.5)]
        [TestCase("-1", -1.0)]
        public void Number_ReadsIntegersAndFractions(string value, double expected) =>
            Assert.That(Args.Number(A(value), "x"), Is.EqualTo(expected));

        [Test]
        public void Number_RejectsText() => Fails(() => Args.Number(A("'2'"), "x"), "'x' must be a number.");

        [TestCase("1", 1)]
        [TestCase("10", 10)]
        [TestCase("4.0", 4)]
        public void Int_AcceptsWholeNumbersIncludingTheBounds(string value, int expected) =>
            Assert.That(Args.Int(A(value), "x", 5, 1, 10), Is.EqualTo(expected));

        [TestCase("0")]
        [TestCase("11")]
        [TestCase("2.5")]
        public void Int_RejectsEverythingElse(string value) =>
            Fails(() => Args.Int(A(value), "x", 5, 1, 10), "'x' must be a whole number between 1 and 10.");

        [TestCase("NaN")]
        [TestCase("Infinity")]
        [TestCase("-Infinity")]
        public void Number_RejectsNaNAndInfinity(string value) =>
            Fails(() => Args.Number(A(value), "x"), "'x' must be a finite number.");

        [Test]
        public void Int_RejectsHugeIntegersLikeAnyOtherOutOfRangeValue() =>
            Fails(() => Args.Int(A("99999999999999999999999"), "x", 5, 1, 10), "'x' must be a whole number between 1 and 10.");

        [Test]
        public void StringList_AcceptsAStringOrAnArrayAndDropsBlanks()
        {
            Assert.That(Args.StringList(A("' a '"), "x"), Is.EqualTo(new[] { "a" }));
            Assert.That(Args.StringList(A("['a',' b ','']"), "x"), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(Args.StringList(A("[' ']"), "x"), Is.Null);
            Assert.That(Args.StringList(A("[]"), "x"), Is.Null);
        }

        [TestCase("5")]
        [TestCase("['a',5]")]
        [TestCase("['a',null]")]
        [TestCase("{'a':'b'}")]
        public void StringList_RejectsOtherTypes(string value) =>
            Fails(() => Args.StringList(A(value), "x"), "'x' must be an array of strings.");

        [Test]
        public void Date_ReadsIsoDates() =>
            Assert.That(Args.Date(A("'2024-02-29'"), "x"), Is.EqualTo(new DateTime(2024, 2, 29)));

        [TestCase("'2023-02-29'")]
        [TestCase("'29/02/2024'")]
        [TestCase("'2024-2-9'")]
        [TestCase("'yesterday'")]
        public void Date_RejectsOtherFormats(string value) =>
            Fails(() => Args.Date(A(value), "x"), "'x' must be a date in YYYY-MM-DD format.");

        [Test]
        public void Enum_IgnoresCaseAndReturnsTheCanonicalValue() =>
            Assert.That(Args.Enum(A("'DESC'"), "x", new[] { "asc", "desc" }, "asc"), Is.EqualTo("desc"));

        [Test]
        public void Enum_RejectsUnknownValues() =>
            Fails(() => Args.Enum(A("'up'"), "x", new[] { "asc", "desc" }, "asc"), "'x' must be one of: asc, desc.");
    }
}
