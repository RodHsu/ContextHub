// Contract test double only. Never a provider, identity verifier or production credential factory.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;

public sealed class EnrollmentDispatchSession : DbConnection
{
    public static Guid Provider;
    public static Guid Window;
    public static long Epoch;
    public static string Binding;
    public static Guid Ticket;
    public static string Mode;
    public static int Consumed;
    public static int Admissions;
    public static int Commits;
    public static int ReadOnlyTransactions;
    public bool Released;
    public override string ConnectionString { get; set; }
    public override string Database => "ctx_release_approval";
    public override string DataSource => "isolated-contract-double";
    public override string ServerVersion => "test-only";
    public override ConnectionState State => ConnectionState.Open;
    public override void ChangeDatabase(string value) => throw new NotSupportedException();
    public override void Open() => throw new NotSupportedException();
    public override void Close() { Released = true; }
    protected override void Dispose(bool disposing) { Released = true; base.Dispose(disposing); }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolation) => new EnrollmentDispatchTransaction(this, isolation);
    protected override DbCommand CreateDbCommand() => new EnrollmentDispatchCommand(this);
}
sealed class EnrollmentDispatchTransaction : DbTransaction
{
    readonly DbConnection connection;
    readonly IsolationLevel isolation;
    public EnrollmentDispatchTransaction(DbConnection connection, IsolationLevel isolation) { this.connection = connection; this.isolation = isolation; }
    public override IsolationLevel IsolationLevel => isolation;
    protected override DbConnection DbConnection => connection;
    public override void Commit() { EnrollmentDispatchSession.Commits++; }
    public override void Rollback() { }
}
sealed class EnrollmentDispatchCommand : DbCommand
{
    readonly EnrollmentDispatchParameters parameters = new();
    public EnrollmentDispatchCommand(DbConnection connection) { DbConnection = connection; }
    public override string CommandText { get; set; }
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection DbConnection { get; set; }
    protected override DbTransaction DbTransaction { get; set; }
    protected override DbParameterCollection DbParameterCollection => parameters;
    protected override DbParameter CreateDbParameter() => new EnrollmentDispatchParameter();
    public override void Cancel() { }
    public override void Prepare() { }
    public override int ExecuteNonQuery()
    {
        if (CommandText == "set transaction read only") EnrollmentDispatchSession.ReadOnlyTransactions++;
        return 1;
    }
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    public override object ExecuteScalar()
    {
        if (CommandText.Contains("provider_identity()")) return EnrollmentDispatchSession.Provider;
        if ((Guid)parameters["ticket"].Value != EnrollmentDispatchSession.Ticket ||
            (Guid)parameters["window"].Value != EnrollmentDispatchSession.Window ||
            (long)parameters["epoch"].Value != EnrollmentDispatchSession.Epoch ||
            (string)parameters["binding"].Value != EnrollmentDispatchSession.Binding) throw new InvalidOperationException("dispatch binding changed");
        if (CommandText.StartsWith("call release_authority.consume"))
        {
            if ((string)parameters["operation"].Value != "Install" || (int)parameters["prefix"].Value != 0) throw new InvalidOperationException("dispatch operation changed");
            if (EnrollmentDispatchSession.Mode == "Denied") return false;
            EnrollmentDispatchSession.Consumed++;
            return true;
        }
        if (CommandText.Contains("confirmed("))
        {
            if (EnrollmentDispatchSession.Mode == "ConfirmationLost") throw new IOException("injected receipt loss");
            return EnrollmentDispatchSession.Mode != "NotConfirmed";
        }
        if (CommandText.Contains("admission_ready(")) { EnrollmentDispatchSession.Admissions++; return true; }
        throw new InvalidOperationException("unexpected SQL in routing double");
    }
}
sealed class EnrollmentDispatchParameter : DbParameter
{
    public override DbType DbType { get; set; }
    public override ParameterDirection Direction { get; set; }
    public override bool IsNullable { get; set; }
    public override string ParameterName { get; set; }
    public override string SourceColumn { get; set; }
    public override object Value { get; set; }
    public override bool SourceColumnNullMapping { get; set; }
    public override int Size { get; set; }
    public override void ResetDbType() { }
}
sealed class EnrollmentDispatchParameters : DbParameterCollection
{
    readonly List<DbParameter> values = new();
    public override int Count => values.Count;
    public override object SyncRoot => this;
    public override int Add(object value) { values.Add((DbParameter)value); return values.Count - 1; }
    public override void AddRange(Array value) { foreach (var item in value) Add(item); }
    public override void Clear() => values.Clear();
    public override bool Contains(object value) => values.Contains((DbParameter)value);
    public override bool Contains(string value) => values.Any(x => x.ParameterName == value);
    public override void CopyTo(Array array, int index) => ((ICollection)values).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => values.GetEnumerator();
    public override int IndexOf(object value) => values.IndexOf((DbParameter)value);
    public override int IndexOf(string value) => values.FindIndex(x => x.ParameterName == value);
    public override void Insert(int index, object value) => values.Insert(index, (DbParameter)value);
    public override void Remove(object value) => values.Remove((DbParameter)value);
    public override void RemoveAt(int index) => values.RemoveAt(index);
    public override void RemoveAt(string value) => values.RemoveAt(IndexOf(value));
    protected override DbParameter GetParameter(int index) => values[index];
    protected override DbParameter GetParameter(string value) => values[IndexOf(value)];
    protected override void SetParameter(int index, DbParameter value) => values[index] = value;
    protected override void SetParameter(string name, DbParameter value) => values[IndexOf(name)] = value;
}
