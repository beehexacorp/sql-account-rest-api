using System;
using System.Text.Json.Nodes;
using System.Xml;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using SqlAccountRestAPI.Core;

namespace SqlAccountRestAPI.Helpers;
public class SqlAccountBizObjectHelper
{
    private SqlAccountORM _microORM;
    public SqlAccountBizObjectHelper(SqlAccountORM microORM)
    {
        _microORM = microORM;
    }
    public IEnumerable<IDictionary<string, object>> Query(
        string sql,
        int offset = 0,
        int limit = 100)
    {
        // TODO: (later) add cursor-based query
        // Only a statement that starts with SELECT or WITH is retried after a lost session.
        var results = _microORM.Read(() => _microORM.Query(sql, offset, limit), retry: SqlAccountORM.IsReadOnlySql(sql));
        return results;
    }

    /**
    {
        "entityType": "SL_SO",
        "data": {
           "ORDER_NO": ...,
           "ORDER_NAME": ...,
           "TOTAL_PRICE...,
           "SL_SOD": [...], // cds
           "SL_SO_CUSTOMER": {...}, // cds
        }
    }
    // alternative
    {
        "entityType": "SL_SO",
        "data": {
            "DOCNO":...,
            "DOCKEY":...,
            ...,
            "SL_SODTL": [
                {
                    "DOCNO":...,
                    "DOCKEY":...,
                    "ITEM_CODE":...
                },
                ...
            ],
            "SL_SOKNOCKOFF: [
                {
                    "DOCNO":...,
                    "DOCKEY":...,
                    "ITEM_CODE":...
                },
                ...
            ]
            
        }
    }
    */
    public IDictionary<string, object> AddDetail(
        string entityType,
        IDictionary<string, object?> data)
    {
        return _microORM.Write<IDictionary<string, object>>(progress =>
        {
        using (var bizObj = _microORM.FindBizObject(entityType))
        {
            var mainDataset = bizObj.FindMainDataset();
            bizObj.New();

            foreach (var prop in data)
            {
                var field = mainDataset.Findfield(prop.Key);
                if (field != null)
                {
                    field.value = ToFieldValue(field, prop.Key, prop.Value);
                }
                else if (prop.Value is JsonElement jsonElement && jsonElement.ValueKind == JsonValueKind.Array)
                {
                    // Convert JSON array to a list of dictionaries
                    var childrenData = jsonElement.EnumerateArray()
                                                .Select(item => item.Deserialize<Dictionary<string, object?>>())
                                                .Where(item => item != null)
                                                .Cast<IDictionary<string, object?>>()
                                                .ToList();

                    AddChildrenDataset(bizObj, prop.Key, childrenData);
                }

            }

            // TODO: replace this with add children dataset above
            // if (children != null)
            // {
            //     foreach (var cdsItem in children)
            //     {
            //         AddChildrenDataset(bizObj, cdsItem.EntityType, cdsItem.Data);
            //     }
            // }
            progress.BeforeSave();
            bizObj.Save();

            // IDictionary<string, object> results = new Dictionary<string, object>();
            // var fields = mainDataset.Fields;
            // for (var i = 0; i < fields.Count; i++)
            // {
            //     var field = fields.Items(i);
            //     results.Add(field.FieldName, field.value);
            // }
            var result = new Dictionary<string, object>();
            foreach (var field in _microORM.ItemsIterator(mainDataset.Fields))
            {
                result.Add(field.FieldName, field.value);
            }
            // var result = (IDictionary<string, object>)_microORM.ItemsIterator(mainDataset.Fields);
            return result;
            // IvBizObj.Close();
            // System.Runtime.InteropServices.Marshal.ReleaseComObject(IvBizObj);
            // if (lMainDataSet.FindField("DOCNO") != null)
            //     return new JObject { { "DOCNO", lMainDataSet.FindField("DOCNO").value.ToString() } };
            // return new JObject { { "CODE", lMainDataSet.FindField("CODE").value.ToString() } };
        }
        });
    }

    private void AddChildrenDataset(SqlAccountBizObject bizObject, string datasetName, IEnumerable<IDictionary<string, object?>>? cdsData)
    {
        var lCdsDataSet = bizObject.FindDataset(datasetName);
        var defaultSubDataSetExistFlag = false;
        if (lCdsDataSet.RecordCount != 0)
            defaultSubDataSetExistFlag = true;
        cdsData = cdsData ?? new List<IDictionary<string, object?>>();
        foreach (var dataItem in cdsData)
        {

            if (datasetName == "cdsKnockOff") 
                if (!lCdsDataSet.Locate("DocType;DocNo", new object[2] { dataItem["DOCTYPE"]!.ToString()!, dataItem["DOCNO"]!.ToString()!}, false, false))
                    throw new Exception("KnockOff does not exist.");
                
            if (defaultSubDataSetExistFlag)
            {
                lCdsDataSet.Edit();
                defaultSubDataSetExistFlag = false;
            }
            else
                lCdsDataSet.Append();
            foreach (var prop in dataItem)
            {
                var field = lCdsDataSet.Findfield(prop.Key);
                if (field != null)
                {
                    field.value = ToFieldValue(field, prop.Key, prop.Value);
                }
            }
            lCdsDataSet.Post();
        }
    }

    public IDictionary<string, object> Transfer(string fromEntityType, string toEntityType, string docNo)
    {
        return _microORM.Write(progress => TransferUnit(fromEntityType, toEntityType, docNo, progress));
    }

    // One unit: the reads inside it never reset or retry the session.
    private IDictionary<string, object> TransferUnit(string fromEntityType, string toEntityType, string docNo, SqlAccountWriteProgress progress)
    {
        // TODO: what if the entity does not have the DOCNO, but CODE instead?
        // Transfer able object have cds that have DOCNO DOCKEY & FROMDOCKEY fields at least
        var query = $"SELECT * FROM {fromEntityType} WHERE DOCNO='{docNo}'";
        var parameters = new Dictionary<string, object?> { { "@DocNo", docNo } };
        var mainObject = _microORM.QueryFirstOrDefault(query, parameters);
        if (mainObject == null)
        {
            throw new Exception($"The source object {fromEntityType}, DOCNO={docNo} to transform is not found");
        }
        var docKey = mainObject["DOCKEY"];
        using (var IvBizObj = _microORM.FindBizObject(toEntityType!.ToString()))
        {
            var lMainDataSet = IvBizObj.FindMainDataset();

            IvBizObj.New();

            foreach (var prop in mainObject)
            {
                if (new List<string> { "DOCNO", "DOCKEY", "DESCRIPTION", "DATE" }.Any(k => prop.Key.Contains(k) == true))
                {
                    continue;
                }
                var field = lMainDataSet.Findfield(prop.Key);
                if (field != null)
                {
                    // TODO: do we overwrite null values?
                    // "" mean not having | -1 mean default value or auto generated
                    // prop has null values
                    field.value = prop.Value ?? "";
                }
            }

            var lCdsDataSet = IvBizObj.FindDataset("cdsDocDetail");
            var defaultSubDataSetExistFlag = lCdsDataSet.RecordCount != 0;

            var offset = 0;
            const int limit = 100;
            while (true)
            {
                var toTransferDetails = _microORM.Query(
                    "SELECT * FROM " + fromEntityType + "DTL WHERE DOCKEY=" + docKey,
                    offset,
                    limit);
                if (toTransferDetails == null || !toTransferDetails.Any())
                {
                    break;
                }
                offset += limit;
                foreach (var cdsItem in toTransferDetails)
                {
                    if (defaultSubDataSetExistFlag)
                    {
                        lCdsDataSet.Edit();
                        defaultSubDataSetExistFlag = false;
                    }
                    else
                        lCdsDataSet.Append();
                    var taxInclusiveFlag = 0;
                    var taxAmt = 0m;
                    foreach (var prop in cdsItem)
                    {
                        if (new List<string> { "DOCNO", "DOCKEY", "DTLKEY"}.Any(k => prop.Key.Contains(k) == true))
                        {
                            continue;
                        }
                        var field = lCdsDataSet.Findfield(prop.Key);
                        if (field != null)
                        {
                            // Get tax amount
                            if (new List<string> {"TAXAMT"}.Any(k => prop.Key.Contains(k) == true) && decimal.TryParse(prop.Value?.ToString(), out var taxAmtValue))
                            {
                                taxAmt = taxAmtValue;
                            }
                            // Check tax inclusive 
                            if (prop.Key.Contains("TAXINCLUSIVE") && int.TryParse(prop.Value?.ToString(), out var taxInclusiveFlagValue))
                            {
                                taxInclusiveFlag = taxInclusiveFlagValue;
                            }
                            // Handle tax inclusive transfer
                            if (new List<string> { "LOCALAMOUNT", "TAXABLEAMT", "AMOUNT"}.Any(k => prop.Key.Contains(k) == true) &&
                                    decimal.TryParse(prop.Value?.ToString(), out var amountValue))
                            {
                                field.value = taxInclusiveFlag == 1 ? amountValue + taxAmt : amountValue;
                                continue;
                            }
                            // TODO: do we overwrite null values?
                            // "" mean not having | -1 mean default value or auto generated
                            // prop has null values
                            field.value = prop.Value ?? "";
                        }
                    }

                    lCdsDataSet.Findfield("FROMDOCTYPE").value = string.Join("", fromEntityType!.ToString().Split('_').Skip(1));
                    lCdsDataSet.Findfield("FROMDOCKEY").value = docKey;
                    lCdsDataSet.Findfield("FROMDTLKEY").value = cdsItem["DTLKEY"];
                    lCdsDataSet.Post();
                }
            }

            progress.BeforeSave();
            IvBizObj.Save();

            IDictionary<string, object> results = new Dictionary<string, object>();
            foreach (var field in _microORM.ItemsIterator(lMainDataSet.Fields))
            {
                results.Add(field.FieldName, field.value);
            }
            return results;
        }

        // if (lMainDataSet.FindField("DOCNO") != null)
        //     return new JObject { { "DOCNO", lMainDataSet.FindField("DOCNO").value.ToString() } };
        // return new JObject { { "CODE", lMainDataSet.FindField("CODE").value.ToString() } };
    }

    public IDictionary<string, object> Update(string entityType, string mainKey, string fieldKey, string fieldValue, IDictionary<string, object?> data)
    {
        return _microORM.Write(progress => UpdateUnit(entityType, mainKey, fieldKey, fieldValue, data, progress));
    }

    private IDictionary<string, object> UpdateUnit(string entityType, string mainKey, string fieldKey, string fieldValue, IDictionary<string, object?> data, SqlAccountWriteProgress progress)
    {
        using (var bizObj = _microORM.FindBizObject(entityType))
        {

            var mainDataset = bizObj.FindMainDataset();
            var updateObj = bizObj.FindKeyByRef(fieldKey, fieldValue);
            if (!Convert.IsDBNull(updateObj))
            {
                bizObj.Params(mainKey, fieldKey, fieldValue);
                bizObj.Open();
                bizObj.Edit();
                foreach (var prop in data)
                {
                    var field = mainDataset.Findfield(prop.Key);
                    if (field != null)
                    {
                        field.value = ToFieldValue(field, prop.Key, prop.Value);
                    }
                    else if (prop.Value is JsonElement jsonElement && jsonElement.ValueKind == JsonValueKind.Array)
                    {
                        // Convert JSON array to a list of dictionaries
                        var childrenData = jsonElement.EnumerateArray()
                                                    .Select(item => item.Deserialize<Dictionary<string, object?>>())
                                                    .Where(item => item != null)
                                                    .Cast<IDictionary<string, object?>>()
                                                    .ToList();

                        UpdateChildrenDataset(bizObj, prop.Key, childrenData);
                    }

                }
                progress.BeforeSave();
                bizObj.Save();
            }
            var result = new Dictionary<string, object>();
            foreach (var field in _microORM.ItemsIterator(mainDataset.Fields))
            {
                result.Add(field.FieldName, field.value);
            }
            return result;
        }





    }
    public void UpdateChildrenDataset(SqlAccountBizObject bizObject, string datasetName, IEnumerable<IDictionary<string, object?>>? cdsData)
    {
        var lCdsDataSet = bizObject.FindDataset(datasetName);
        cdsData = cdsData ?? new List<IDictionary<string, object?>>();
        var RecordCount = lCdsDataSet.RecordCount;
        foreach (var dataItem in cdsData)
        {
            lCdsDataSet.Edit();
            foreach (var prop in dataItem)
            {
                var field = lCdsDataSet.Findfield(prop.Key);
                if (field != null)
                {
                    field.value = ToFieldValue(field, prop.Key, prop.Value);
                }
            }
            lCdsDataSet.Post();
        }
    }

    // Delphi TFieldType values of the blob fields (ftBlob, ftMemo, ftGraphic, ftFmtMemo, ftWideMemo).
    private static readonly HashSet<int> BlobFieldTypes = new() { 15, 16, 17, 18, 39 };
    private const int GraphicFieldType = 17;
    private static readonly string[] BlobFieldNames = { "NOTE", "PICTURE" };

    /**
    Blob fields (e.g. NOTE, PICTURE) must get a byte array: a .NET string reaches the COM field
    as a UTF-16 BSTR and is stored as UTF-16 bytes. Picture fields take base64 (optionally a
    data URL) and are stored decoded; other blob fields store the text as UTF-8.
    */
    private static object? ToFieldValue(dynamic field, string fieldName, object? value)
    {
        var text = value?.ToString();
        if (text == null)
            return null;

        int? dataType = null;
        try
        {
            dataType = Convert.ToInt32(field.DataType);
        }
        catch
        {
            // DataType is not exposed by every SQL Account version; fall back to the field name.
        }
        var name = fieldName.ToUpperInvariant();
        var isBlob = dataType.HasValue
            ? BlobFieldTypes.Contains(dataType.Value)
            : BlobFieldNames.Any(n => name.Contains(n));
        if (!isBlob)
            return text;

        if (dataType == GraphicFieldType || name.Contains("PICTURE"))
        {
            var base64 = text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && text.Contains(',')
                ? text[(text.IndexOf(',') + 1)..]
                : text;
            var bytes = new byte[base64.Length];
            if (Convert.TryFromBase64String(base64.Trim(), bytes, out var length))
                return bytes[..length];
        }
        return Encoding.UTF8.GetBytes(text);
    }
}