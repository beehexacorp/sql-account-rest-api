using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Core;
public class SqlAccountORM : IDisposable
{
    protected readonly SqlAccountFactory _factory;

    public SqlAccountORM(SqlAccountFactory factory)
    {
        _factory = factory;
    }

    public virtual void Login(string username, string password)
    {
        // TODO: 
        // 1. Store the User & Password in an encrypted file
        // 2. Whenever an application is stopped and restarted, it must re-login using the cached Username & Password    
        if (_factory.RecoveryEnabled)
        {
            _factory.ExplicitLogin(username, password);
            return;
        }
        dynamic app = _factory.GetInstance(autoLogin: false);
        if (app.IsLogin == true)
        {
            app.Logout();
            _factory.Release();
            
            app = _factory.GetInstance(autoLogin: false);
        }
        app.Login(username, password);
    }

    /// <summary>Runs a read through the session manager: recovered and retried once when the session is lost.</summary>
    public T Read<T>(Func<T> operation, bool retry = true) => _factory.Read(operation, retry);

    /// <summary>Runs a write as one unit; call progress.BeforeSave() right before Save().</summary>
    public T Write<T>(Func<SqlAccountWriteProgress, T> operation) => _factory.Write(operation);

    /// <summary>True when the statement starts with SELECT or WITH, after whitespace and comments.</summary>
    public static bool IsReadOnlySql(string? sql)
    {
        var s = sql ?? "";
        var i = 0;
        while (true)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (string.CompareOrdinal(s, i, "--", 0, 2) == 0)
            {
                var end = s.IndexOf('\n', i);
                if (end < 0) return false;
                i = end + 1;
            }
            else if (string.CompareOrdinal(s, i, "/*", 0, 2) == 0)
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 2;
            }
            else break;
        }
        return StartsWithKeyword(s, i, "SELECT") || StartsWithKeyword(s, i, "WITH");
    }

    private static bool StartsWithKeyword(string s, int index, string keyword)
    {
        if (string.Compare(s, index, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        var next = index + keyword.Length;
        return next == s.Length || !(char.IsLetterOrDigit(s[next]) || s[next] == '_' || s[next] == '$');
    }

    public SqlAccountBizObject FindBizObject(string name)
    {
        dynamic app = _factory.GetInstance();
        var result = new SqlAccountBizObject(app.BizObjects.Find(name));
        return result;
    }

    public IEnumerable<string> GetFields(string entityType, int limit, int offset)
    {
        return Read<IEnumerable<string>>(() =>
        {
            dynamic app = _factory.GetInstance();
            var fields = app.DBManager.NewDataSet($@"SELECT * 
FROM {entityType}
OFFSET 0 ROWS
FETCH NEXT 1 ROWS ONLY").Fields;
            return ((IEnumerable<string>)FieldIterator(fields)).ToList();
        });
        // var results = new List<string>();
        // foreach (var field in fields)
        // {
        //     results.Add(field.FieldName);
        // }
        // return results;
    }

    public dynamic CreateDataset(string sql)
    {
        // TODO: use params
        dynamic app = _factory.GetInstance();
        return app.DBManager.NewDataSet(sql);
    }

    public IDictionary<string, object>? QueryFirstOrDefault(string sql, IDictionary<string, object?>? @params = null)
    {
        return Read(() => QueryFirstOrDefaultUnguarded(sql));
    }

    private IDictionary<string, object>? QueryFirstOrDefaultUnguarded(string sql)
    {
        sql = $@"{sql}
OFFSET 0 ROWS
FETCH NEXT 1 ROWS ONLY";
        var dataset = CreateDataset(sql);
        try
        {
            dataset.First();
            if (dataset.eof)
            {
                return null;
            }
            var fields = dataset.Fields;

            var item = ((IEnumerable<dynamic>)ItemsIterator(fields))
                .ToDictionary(
                    field => (string)field.FieldName,
                    field => field.value
                );

            return item;
        }
        finally
        {
            if (dataset != null)
            {
                SqlAccountComHost.ReleaseComObject(dataset);
            }
        }
    }

    public IEnumerable<IDictionary<string, object>> Query(string sql, int offset = 0, int limit = 100)
    {
        return Read(() =>
        {
            var results = new List<IDictionary<string, object>>();
            foreach (var item in AsIterator(sql, offset, limit))
            {
                results.Add(item);
            }
            return results;
        });
    }
    public IEnumerable<IDictionary<string, object>> AsIterator(string sql, int offset = 0, int limit = 100)
    {
        if(limit>0){
            sql = $@"{sql} 
OFFSET {offset} ROWS 
FETCH NEXT {limit} ROWS ONLY";
        }
        
        var dataset = CreateDataset(sql);
        try
        {
            dataset.First();
            while (!dataset.eof)
            {
                IEnumerable<dynamic> fields = ItemsIterator(dataset.Fields);
                var item = fields
                .ToDictionary(
                    field => (string)field.FieldName,
                    field => field.AsString != null ? field.value : ""
                );
                dataset.Next();

                yield return item;
            }
        }
        finally
        {
            if (dataset != null)
            {
                SqlAccountComHost.ReleaseComObject(dataset);
            }
        }
    }
    public IEnumerable<string> FieldIterator(dynamic fields){
        foreach (var field in ItemsIterator(fields)){
            yield return field.FieldName;
        }
    }
    public IEnumerable<dynamic> ItemsIterator(dynamic fields){
        for (var i = 0; i < fields.Count; i++){
            yield return fields.Items(i);
        }
    }
    public IEnumerable<IDictionary<string, object>> GroupQuery(
        string sql,
        HashSet<string> mainFields,
        string groupBy,
        string cdsName,
        int limit,
        int offset
    )
    {
        return Read(() => AsIterator(sql, offset, limit)
            .GroupBy(x => x[groupBy].ToString()!)
            .Select(groupped =>
            {
                var firstRecord = groupped.First();
                var customerItem = mainFields.ToDictionary(f => f, f => firstRecord[f]);
                var childrenDataset = groupped
                    .Select(item => item
                        .Where(field => !mainFields.Contains(field.Key)) 
                        .ToDictionary(
                            field => field.Key, 
                            field => field.Value
                        )  
                    )
                    .ToList();
                customerItem.Add(cdsName, childrenDataset);
                return customerItem;
            })
            .ToList());
    }
    public void Dispose()
    {
        if (_factory != null)
        {
            _factory.Dispose();
        }
    }
}