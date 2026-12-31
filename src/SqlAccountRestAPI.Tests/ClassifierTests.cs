using System.Runtime.InteropServices;
using SqlAccountRestAPI.Core;

namespace SqlAccountRestAPI.Tests;

public class ClassifierTests
{
    [Theory]
    [InlineData("Error writing data to the connection.")]
    [InlineData("error reading data from the connection")]
    [InlineData("Unable to complete network request to host \"x\".")]
    [InlineData("Connection lost to database")]
    public void FirebirdConnectionTexts_AreLost(string message) =>
        Assert.True(SqlAccountSessionClassifier.IsSessionLost(new Exception(message)));

    [Theory]
    [InlineData(0x800706BA)]
    [InlineData(0x80010108)]
    [InlineData(0x800706BE)]
    [InlineData(0x800401FD)]
    public void ComDisconnectHResults_AreLost(uint hresult) =>
        Assert.True(SqlAccountSessionClassifier.IsSessionLost(
            new System.Reflection.TargetInvocationException(new COMException("x", unchecked((int)hresult)))));

    [Fact]
    public void InnerAndAggregateExceptions_AreSearched() =>
        Assert.True(SqlAccountSessionClassifier.IsSessionLost(
            new AggregateException(new Exception("a"), new Exception("b", new Exception("Error writing data to the connection")))));

    [Theory]
    [InlineData("Dynamic SQL Error. Token unknown")]
    [InlineData("Invalid password")]
    [InlineData("Customer code is required")]
    public void OtherErrors_AreNotLost(string message) =>
        Assert.False(SqlAccountSessionClassifier.IsSessionLost(new Exception(message)));

    [Fact]
    public void OtherComErrors_AreNotLost() =>
        Assert.False(SqlAccountSessionClassifier.IsSessionLost(new COMException("x", unchecked((int)0x80004005))));

    [Theory]
    [InlineData("Invalid password", true)]
    [InlineData("Incorrect user name or password", true)]
    [InlineData("Password expired", false)]
    [InlineData("Error writing data to the connection", false)]
    public void WrongPassword_IsNarrow(string message, bool expected) =>
        Assert.Equal(expected, SqlAccountSessionClassifier.IsWrongPassword(new Exception(message)));

    [Theory]
    [InlineData("SELECT * FROM X", true)]
    [InlineData("  \n\tselect 1 from x", true)]
    [InlineData("-- c\nSELECT 1", true)]
    [InlineData("/* a */ /* b */ WITH t AS (SELECT 1) SELECT * FROM t", true)]
    [InlineData("UPDATE X SET A=1", false)]
    [InlineData("SELECTED", false)]
    [InlineData("-- SELECT", false)]
    [InlineData("/* SELECT */ DELETE FROM X", false)]
    [InlineData("EXECUTE PROCEDURE P", false)]
    [InlineData("", false)]
    public void ReadOnlySql(string sql, bool expected) =>
        Assert.Equal(expected, SqlAccountORM.IsReadOnlySql(sql));
}
