using System;
using NUnit.Framework;
using WebViewControl.Native;

namespace Tests.WebView {

    public class NativeJsonTests {

        private class Node {
            public string Name { get; set; }
            public Node Parent { get; set; }
            public Node Child { get; set; }
        }

        private enum Color { Red = 1, Green = 2 }

        [Test(Description = "A back reference is written as null: the parent and the child of an object do not fail the whole call")]
        public void BackReferencesAreWrittenAsNull() {
            var parent = new Node { Name = "parent" };
            var child = new Node { Name = "child", Parent = parent };
            parent.Child = child;

            var json = NativeJson.Serialize(parent);

            StringAssert.Contains("\"Name\":\"child\"", json);
            StringAssert.Contains("\"Parent\":null", json);
        }

        [Test(Description = "Null is written as the json null")]
        public void NullIsWrittenAsNull() {
            Assert.AreEqual("null", NativeJson.Serialize(null));
        }

        [Test(Description = "Enums are sent as numbers, and read as numbers or as names")]
        public void EnumsAreNumbersWhenWrittenAndLeniantWhenRead() {
            Assert.AreEqual("2", NativeJson.Serialize(Color.Green));
            Assert.AreEqual(Color.Green, NativeJson.DeserializeResult<Color>("2"));
            Assert.AreEqual(Color.Green, NativeJson.DeserializeResult<Color>("\"Green\""));
        }

        [Test(Description = "A number can be read from a string and the names of the properties are case insensitive")]
        public void ParametersAreReadLeniently() {
            var node = NativeJson.DeserializeResult<Node>("{\"name\":\"a\"}");
            Assert.AreEqual("a", node.Name);
            Assert.AreEqual(12, NativeJson.DeserializeResult<int>("\"12\""));
        }

        [Test(Description = "A script result of null is the default value of the type, an empty array for arrays")]
        public void NullResultIsTheDefaultValue() {
            Assert.AreEqual(0, NativeJson.DeserializeResult<int>("null"));
            Assert.IsNull(NativeJson.DeserializeResult<string>(""));
            Assert.AreEqual(0, NativeJson.DeserializeResult<string[]>("null").Length);
        }

        [Test(Description = "An object parameter takes the closest type: integers are long, texts stay texts, also when they look like dates")]
        public void ObjectValuesTakeTheClosestType() {
            Assert.AreEqual(5L, NativeJson.DeserializeResult<object>("5"));
            Assert.AreEqual(1.5, NativeJson.DeserializeResult<object>("1.5"));
            Assert.AreEqual(true, NativeJson.DeserializeResult<object>("true"));
            Assert.AreEqual("text", NativeJson.DeserializeResult<object>("\"text\""));
            Assert.AreEqual("2024-01-02", NativeJson.DeserializeResult<object>("\"2024-01-02\""));
            Assert.AreEqual("2024-01-02T03:04:05Z", NativeJson.DeserializeResult<object>("\"2024-01-02T03:04:05Z\""));
        }

        [Test(Description = "A DateTime target still reads the ISO text of a date")]
        public void DateTimeValuesAreReadFromTheirText() {
            Assert.AreEqual(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), NativeJson.DeserializeResult<DateTime>("\"2024-01-02T03:04:05Z\"").ToUniversalTime());
        }

        [Test(Description = "NaN and the infinities are written with their names (JavaScript values)")]
        public void NamedFloatingPointLiteralsAreAllowed() {
            Assert.AreEqual("\"NaN\"", NativeJson.Serialize(double.NaN));
        }
    }
}
