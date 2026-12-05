using Microsoft.Extensions.Logging;
using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Core.Interfaces.NeuralNets;
using Fe.Core.Registry;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using ES.Data.SQLSource;
using ES.Data.SQLSource.Data;
using ES.Data.SQLSource.Data.SQLTypes;
using SQLite;
using SQLitePCL;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ES.Engine.Data
{
    public class SQLSource : IdentifiableBase, IDataSource
    { 
        #region Constants
        #endregion

        #region Members
        // Empty object array for
        //  SQL queries
        private static object[] _emptyParams = new object[0];
        
        // Initialization flag
        private static bool _initialized = false;

        // SQL connection
        private static SQLiteConnection _connection;

        /// <summary>
        /// The database should contain these tables
        /// </summary>
        private static IEnumerable<Type> _tables = new List<Type>()
        {
            typeof(EnvironmentalSetting),
            typeof(Member),
            typeof(MemberPermission),
            typeof(Network),
            typeof(Permission),
            typeof(TypeName)
        };

        /// <summary>
        /// Mapping of interface type to object type
        /// </summary>
        private static IDictionary<Type, Type> _typeMappings = new Dictionary<Type, Type>()
        {
            { typeof(IEnvironmentalSetting), typeof(EnvironmentalSetting) },
            { typeof(IMemberPermission), typeof(MemberPermission) },
            { typeof(IMember), typeof(Member) },
            { typeof(INetwork), typeof(Network) },
            { typeof(IPermission), typeof(Permission) },
            { typeof(ITypeName), typeof(TypeName) }
        };

        /// <summary>
        /// Map of interface type to colum names
        ///  for select statement
        /// </summary>
        private static IDictionary<Type, string> _selectedColumnsForType = new Dictionary<Type, string>()
        {
            { typeof(IEnvironmentalSetting), "" },
            { typeof(IMemberPermission), "" },
            { typeof(IMember), "" },
            { typeof(INetwork), "" },
            { typeof(IPermission), "" },
            { typeof(ITypeName), "" }
        };
        #endregion

        #region Properties
        /// <summary>
        /// Name of the source SQLite database
        /// </summary>
        public string SourceName => "SQLite Database";

        /// <summary>
        /// Database location
        /// </summary>
        public string Location
        {
            get
            {
                if (GlobalRegistry.TryGetValue(GlobalRegistry.DB_PATH, out string path))
                    return path;

                throw new Exception("No registered database source");
            }
        }

        /// <summary>
        /// The SQLite connection
        /// </summary>
        private SQLiteConnection DBConn
        {
            get
            {
                if (_connection == null)
                    LoadConnection();

                return _connection;
            }
        }
        #endregion

        #region Constructor
        public SQLSource()
        {
            if (!Init())
                throw new Exception($"Failed to initialize");
        }
        #endregion

        #region Methods
        public bool TryResolveDataObject(IDataObject source, out object result)
        {
            result = null;

            try
            {
                if (source == null)
                    throw new Exception("Cannot resolve a null data source");

                result = source.Value;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve due to exception", exc);

                return false;
            }

            return true;
        }

        public bool TryDeleteDataObjectById(Type dataObjectType, string id)
        {
            try
            {
                // Network
                if (dataObjectType == typeof(INetwork))
                    return TryQuery<Network>($"DELETE FROM {nameof(Network)} WHERE NetworkID LIKE \"{id}\"", out _);

                // Permission
                else if (dataObjectType == typeof(IPermission))
                {
                    bool res = TryQuery<Permission>($"DELETE FROM {nameof(Permission)} WHERE PermissionID LIKE \"{id}\"", out _);
                    res &= TryQuery<MemberPermission>($"DELETE FROM {nameof(MemberPermission)} WHERE PermissionID LIKE \"{id}\"", out _);

                    return res;
                }

                // Member
                else if (dataObjectType == typeof(IMember))
                {
                    bool res = TryQuery<Member>($"DELETE FROM {nameof(Member)} WHERE MemberID LIKE \"{id}\"", out _);
                    res &= TryQuery<MemberPermission>($"DELETE FROM {nameof(MemberPermission)} WHERE MemberID LIKE \"{id}\"", out _);

                    return res;
                }

                // TypeName
                else if (dataObjectType == typeof(ITypeName))
                    return TryQuery<TypeName>($"DELETE FROM {nameof(TypeName)} WHERE TypeNameID LIKE \"{id}\"", out _);

                // Environmental Setting
                else if (dataObjectType == typeof(IEnvironmentalSetting))
                    return TryQuery<EnvironmentalSetting>($"DELETE FROM {nameof(EnvironmentalSetting)} WHERE SettingID LIKE \"{id}\"", out _);

                // Error
                throw new Exception($"No provider for type {dataObjectType}");
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete data object using id {id}", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Get all data objects for a type
        /// </summary>
        /// <param name="type"></param>
        /// <param name="res"></param>
        /// <returns></returns>
        /// <exception cref="NotImplementedException"></exception>
        public bool TryGetDataObjects(Type type, IDictionary<string, Func<object, bool>> criteria, out IEnumerable<IDataObject> res)
        {
            IList<IDataObject> agg = new List<IDataObject>();
            res = agg;

            try
            {
                // Network ( Builds from net-layer-associations, network, and layer)
                if (type == typeof(INetwork))
                    return GetAllNetworks(out agg);

                // Permission
                else if (type == typeof(IPermission))
                    return GetAllPermissions(out agg);

                // Member
                else if (type == typeof(IMember))
                    return GetAllMembers(out agg);

                // TypeName
                else if (type == typeof(ITypeName))
                    return GetAllTypeNames(out agg);

                // Environmental Setting
                else if (type == typeof(IEnvironmentalSetting))
                    return GetAllEnvironmentalSettings(out agg);

                // Error
                throw new Exception($"No provider for type {type}");
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get data objects for type {type.FullName}", exc);

                return false;
            }
        }

        private bool GetAllEnvironmentalSettings(out IList<IDataObject> res)
        {
            res = null;

            try
            {
                // The query result
                IEnumerable<EnvironmentalSetting> resOfEnvironmentalSettingQuery;

                // The query
                string environmentalSettingQuery = $"SELECT * FROM {nameof(EnvironmentalSetting)}";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(environmentalSettingQuery, out resOfEnvironmentalSettingQuery, new object[0]))
                    throw new Exception($"Query failed: {environmentalSettingQuery}");

                // Return false for not found
                if (!resOfEnvironmentalSettingQuery.Any())
                    return false;

                // Build list
                res = new List<IDataObject>();

                foreach (var item in resOfEnvironmentalSettingQuery)
                    res.Add(new EnvironmentalSettingModel(item));

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building environmentalsetting data object",exc);

                return false;
            }

            return true;
        }

        private bool GetAllTypeNames(out IList<IDataObject> res)
        {
            res = null;

            try
            {
                // The query result
                IEnumerable<TypeName> resOfTypeNameQuery;

                // The query
                string typeNameQuery = $"SELECT * FROM {nameof(TypeName)}";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(typeNameQuery, out resOfTypeNameQuery, new object[0]))
                    throw new Exception($"Query failed: {typeNameQuery}");

                // Return false for not found
                if (!resOfTypeNameQuery.Any())
                    return false;

                // Build list
                res = new List<IDataObject>();

                foreach (var item in resOfTypeNameQuery)
                    res.Add(new TypeNameModel(item));

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building typename data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool GetAllMembers(out IList<IDataObject> res)
        {
            res = null;

            try
            {
                // The query result
                IEnumerable<Member> resOfMemberQuery;

                // The query
                string memberQuery = $"SELECT * FROM {nameof(Member)}";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(memberQuery, out resOfMemberQuery, new object[0]))
                    throw new Exception($"Query failed: {memberQuery}");

                // Return false for not found
                if (!resOfMemberQuery.Any())
                    return false;

                // Build list
                res = new List<IDataObject>();

                foreach (var item in resOfMemberQuery)
                    res.Add(new MemberModel(item));

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building member data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool GetAllPermissions(out IList<IDataObject> res)
        {
            res = null;

            try
            {
                // The query result
                IEnumerable<Permission> resOfPermissionQuery;

                // The query
                string permissionQuery = $"SELECT * FROM {nameof(Permission)}";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(permissionQuery, out resOfPermissionQuery, new object[0]))
                    throw new Exception($"Query failed: {permissionQuery}");

                // Return false for not found
                if (!resOfPermissionQuery.Any())
                    return false;

                // Build list
                res = new List<IDataObject>();

                foreach (var item in resOfPermissionQuery)
                    res.Add(new PermissionModel(item));

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building permission data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool GetAllNetworks(out IList<IDataObject> res)
        {
            res = null;

            try
            {
                // The query result
                IEnumerable<Network> resOfNetworkQuery;

                // The query
                string networkQuery = $"SELECT * FROM {nameof(Network)}";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(networkQuery, out resOfNetworkQuery, new object[0]))
                    throw new Exception($"Query failed: {networkQuery}");

                // Return false for not found
                if (!resOfNetworkQuery.Any())
                    return false;

                // Build list
                res = new List<IDataObject>();

                foreach (var item in resOfNetworkQuery)
                    res.Add(new NetworkModel(item));

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building network data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        /// <summary>
        /// Load the connection to the 
        ///  SQLite database
        /// </summary>
        private void LoadConnection()
        {
            _connection = new SQLiteConnection(Location);

            if (!VerifyDatabaseIntegrity())
                throw new Exception("Database determined to be corrupted");
        }

        /// <summary>
        /// Get a data object from the database
        /// </summary>
        public bool TryGetDataObject(Type type, string id, out IDataObject result)
        {
            // Network ( Builds from net-layer-associations, network, and layer)
            if (type == typeof(INetwork))
                return TryBuildNetwork(id, out result);

            // Permission
            else if (type == typeof(IPermission))
                return TryBuildPermission(id, out result);

            // Member
            else if (type == typeof(IMember))
                return TryBuildMember(id, out result);

            // TypeName
            else if (type == typeof(ITypeName))
                return TryBuildTypeName(id, out result);

            // Environmental Setting
            else if (type == typeof(IEnvironmentalSetting))
                return TryBuildEnvironmentalSetting(id, out result);

            // Error
            throw new Exception($"No provider for type {type}");
        }

        /// <summary>
        /// Get multiple objects matching criteria
        ///  given in dictionary
        /// </summary>
        public bool TryGetDataObjects(Type type, IDictionary<string, string> criteria, out IList<IDataObject> results)
        {
            results = new List<IDataObject>();

            try
            {
                // Query builder string
                StringBuilder queryBldr = new StringBuilder();

                // Check for invalid type
                if (!_typeMappings.ContainsKey(type))
                    throw new Exception("Invalid type");

                // Return type from type mappings
                Type returnType = _typeMappings[type];

                // Add select portion
                queryBldr.Append($"SELECT * FROM {returnType.Name} ");

                // Add where portion
                queryBldr.Append("WHERE ");
                int curIndex = 0;
                foreach (KeyValuePair<string, string> kvp in criteria)
                {
                    queryBldr.Append($"{kvp.Key} = {kvp.Value} ");

                    if (curIndex == _typeMappings.Count - 1)
                        break;

                    queryBldr.Append("AND ");

                    curIndex++;
                }

                // Build the query
                string query = queryBldr.ToString();
                query = query.Trim();

                // The query result
                IEnumerable<Network> resOfNetworkQuery;

                // Perform the query
                if (!TryQuery(query, out resOfNetworkQuery))
                    throw new Exception($"Corrupted query {query}");

                // Gather the results
                foreach (Network network in resOfNetworkQuery)
                    results.Add(new NetworkModel(network));
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get data objects of type {type.Name}", exc);

                return false;
            }

            return true;
        }

        public bool TryGetDataObjects(Type type, out IList<IDataObject> res)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Try to save a data object
        /// </summary>
        /// <param name="newObject"></param>
        /// <returns></returns>
        /// <exception cref="NotImplementedException"></exception>
        public bool TrySaveDataObject(IDataObject newObject)
        {
            if (newObject == null)
                throw new ArgumentException("Data object cannot be null");

            try
            {
                Type sqlType = GetSqlType(newObject);

                if (!TryUpdate(newObject.Value, sqlType, true))
                    return TryInsert(newObject.Value, sqlType);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to save object of type {newObject.DataType}", exc);

                return false;
            }
        }

        /// <summary>
        /// Verify the database integrity
        /// </summary>
        private bool _isVerified = false;
        private bool VerifyDatabaseIntegrity()
        {
            if (_isVerified)
                return true;

            // Check for existing connection
            if (_connection == null)
                return false;

            // Check for existing tables
            IEnumerable<TableMapping> mappings = _connection.TableMappings;

            // There should be no unknown tables
            foreach (TableMapping mapping in mappings)
            {
                // Irrelevant table
                if (mapping.TableName.Equals("ColumnInfo"))
                    continue;

                if (!_tables.Contains(mapping.MappedType))
                {
                    Logging.Error($"Table {mapping.TableName} is not in the known table list");
                    return false;
                }
            }

            // There should be no missing tables
            foreach (Type type in _tables)
                if (!mappings.Any(x => x.MappedType == type))
                    if (!TryCreateTable(type))
                    {
                        Logging.Error($"Table for type {type.Name} does not exist in SQLite database and creation of this table has failed");

                        return false;
                    }

            _isVerified = true;

            return true;
        }

        private bool Init()
        {
            // Return if already
            //  initialized
            if (_initialized)
                return true;

            // Initialize batteries 
            Batteries_V2.Init();

            /*try
            {
                _insertionPaths[typeof(INetwork).Name] = (x) => TryInsertNetworkModel((INetwork)x);
                _insertionPaths[typeof(IEnvironmentalSetting).Name] = (x) => TryInsertEnvironmentalSetting((IEnvironmentalSetting)x);
                _insertionPaths[typeof(IMember).Name] = (x) => TryInsertMemberModel((IMember)x);
                _insertionPaths[typeof(IPermission).Name] = (x) => TryInsertPermissionModel((IPermission)x);
                _insertionPaths[typeof(ITypeName).Name] = (x) => TryInsertTypeNameModel((ITypeName)x);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to initialize insertion paths");

                return false;
            }*/

            _initialized = true;


            return true;
        }

        #region Build Objects
        private bool TryBuildNetwork(string id, out IDataObject result)
        {
            result = null;

            try
            {
                // The query result
                IEnumerable<Network> resOfNetworkQuery;

                // The query
                string networkQuery = $"SELECT * FROM {nameof(Network)} WHERE NetworkID = \"{id}\"";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(networkQuery, out resOfNetworkQuery, new object[0]))
                    throw new Exception($"Query failed: {networkQuery}");

                // Return false for not found
                if (!resOfNetworkQuery.Any())
                    return false;

                // Get the first result
                result = new NetworkModel(resOfNetworkQuery.First());

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building network data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool TryBuildPermission(string id, out IDataObject result)
        {
            result = null;

            try
            {
                // The query result
                IEnumerable<Permission> resOfQuery;

                // The query
                string query = $"SELECT * FROM {nameof(Permission)} WHERE PermissionID = \"{id}\"";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(query, out resOfQuery, new object[1] { id }))
                    throw new Exception($"Query failed: {query}");

                // Return false for not found
                if (!resOfQuery.Any())
                    return false;

                // Get the first result
                result = new PermissionModel(resOfQuery.First());

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building permission data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }
        private bool TryBuildMember(string id, out IDataObject result)
        {
            result = null;

            try
            {
                // The query result
                IEnumerable<Member> resOfQuery;

                // The query
                string query = $"SELECT * FROM {nameof(Member)} WHERE MemberID = \"{id}\"";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(query, out resOfQuery, new object[1] { id }))
                    throw new Exception($"Query failed: {query}");

                // Return false for not found
                if (!resOfQuery.Any())
                    return false;

                // Get the first result
                result = new MemberModel(resOfQuery.First());

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building member data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }
        private bool TryBuildTypeName(string id, out IDataObject result)
        {
            result = null;

            try
            {
                // The query result
                IEnumerable<TypeName> resOfQuery;

                // The query
                string query = $"SELECT * FROM {nameof(TypeName)} WHERE TypeNameID = \"{id}\"";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(query, out resOfQuery, new object[1] { id }))
                    throw new Exception($"Query failed: {query}");

                // Return false for not found
                if (!resOfQuery.Any())
                    return false;

                // Get the first result
                result = new TypeNameModel(resOfQuery.First());

            }
            catch (Exception exc)
            {
                Logging.Error($"Error building type name data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool TryBuildEnvironmentalSetting(string id, out IDataObject result)
        {
            result = null;

            try
            {
                // The query result
                IEnumerable<EnvironmentalSetting> resOfQuery;

                // The query
                string query = $"SELECT * FROM {nameof(EnvironmentalSetting)} WHERE SettingID = \"{id}\"";

                // Attempt a query, throw on SQL failure
                if (!TryQuery(query, out resOfQuery, new object[1] { id }))
                    throw new Exception($"Query failed: {query}");

                // Return false for not found
                if (!resOfQuery.Any())
                    return false;

                // Get the first result
                EnvironmentalSetting res = resOfQuery.First();

                result = new EnvironmentalSettingModel(res);
            }
            catch (Exception exc)
            {
                Logging.Error($"Error building environmental setting data object: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private bool TryInsertNetworkModel(INetwork network)
        {
            try
            {
                // Try to grab the serialized
                //  output first
                if (!CrossPlatSerializer.TrySerialize(network, out var serializedOutput))
                    return false;

                // Start a transaction
                DBConn.BeginTransaction();

                // Create new network
                Network sql = new Network()
                {
                    Description = network.Description,
                    MemberID = network.MemberId,
                    NetworkID = network.Identifier,
                    Blob = serializedOutput
                };

                // Insert and track the
                //  inserted row count
                int addedRows = DBConn.Insert(sql);

                // Return failure if
                //  count is zero
                if (addedRows == 0)
                    return false;

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert network: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        private bool TryInsertTypeNameModel(ITypeName x)
        {
            try
            {
                // Create new type name
                TypeName sql = new TypeName()
                {
                    TypeNameID = x.TypeNameID,
                    TypeNameMapping = x.TypeNameMapping
                };

                // Start a transaction
                DBConn.BeginTransaction();

                // Insert and track the
                //  inserted row count
                int addedRows = DBConn.Insert(sql);

                // Return failure if
                //  count is zero
                if (addedRows == 0)
                    return false;

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert type name: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        private bool TryInsertPermissionModel(IPermission x)
        {
            try
            {
                // Create new permission
                Permission sql = new Permission()
                {
                    Description = x.Description,
                    PermissionID = x.PermissionID
                };

                // Start a transaction
                DBConn.BeginTransaction();

                // Insert and track the
                //  inserted row count
                int addedRows = DBConn.Insert(sql);

                // Return failure if
                //  count is zero
                if (addedRows == 0)
                    return false;

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert type name: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        private bool TryInsertMemberModel(IMember x)
        {
            try
            {
                Member sql = new Member()
                {
                    Email = x.Email,
                    MemberID = x.MemberID,
                    Name = x.Name,
                    PasswordHash = x.PasswordHash
                };

                // Start a transaction
                DBConn.BeginTransaction();

                // Insert and track the
                //  inserted row count
                int addedRows = DBConn.Insert(sql);

                // Return failure if
                //  count is zero
                if (addedRows == 0)
                    return false;

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert type name: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        private bool TryInsertEnvironmentalSetting(IEnvironmentalSetting x)
        {
            try
            {
                // Try to serialize the setting value
                if (!CrossPlatSerializer.TrySerialize(x.Value, out string serializedValue))
                    return false;

                // Create SQL object
                EnvironmentalSetting sql = new EnvironmentalSetting()
                {
                    Platform = x.Platform,
                    SettingID = x.SettingID,
                    Value = serializedValue
                };

                // Start a transaction
                DBConn.BeginTransaction();

                // Insert and track the
                //  inserted row count
                int addedRows = DBConn.Insert(sql);

                // Return failure if
                //  count is zero
                if (addedRows == 0)
                    return false;

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert environmental setting: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }
        #endregion

        #region SQL Helper
        private Type GetSqlType(IDataObject obj)
        {
            if (_typeMappings.ContainsKey(obj.DataType))
                return _typeMappings[obj.DataType];

            throw new Exception($"No type mapping for DataObject of type: {obj.DataType}");
        }

        /// <summary>
        /// Create a table in the database
        /// </summary>
        private bool TryCreateTable<T>()
        {
            if (DBConn == null)
                return false;

            try
            {
                // Start a transaction
                DBConn.BeginTransaction();

                // Create the table
                DBConn.CreateTable<T>();

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Error creating tabble of type {typeof(T)}: {exc.Message}");
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        /// <summary>
        /// Trye to create a table
        /// </summary>
        private bool TryCreateTable(Type type)
        {
            if (DBConn == null)
                return false;

            try
            {
                // Start a transaction
                DBConn.BeginTransaction();

                // Create table
                DBConn.CreateTable(type);

                // Commit on success
                DBConn.Commit();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to create table of type {type}: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        /// <summary>
        /// Try insert into database
        /// </summary>
        private bool TryInsert(object obj, Type typeOfObject)
        {
            if (DBConn == null)
                return false;

            try
            {
                // Create SQL wrapper class
                //  version of the source
                //  object
                if (obj.GetType() != typeOfObject)
                    obj = FixType(obj, typeOfObject);

                // Start a transaction
                DBConn.BeginTransaction();

                // SQL Insert call
                int count = DBConn.Insert(obj, typeOfObject);

                // Error case
                if (count == 0)
                    throw new Exception($"Failed to insert {obj} into table");

                // Commit on success
                DBConn.Commit();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to insert {obj.GetType()} into database", exc);

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        /// <summary>
        /// Try insert into database
        /// </summary>
        private bool TryUpdate(object obj, Type typeOfObject, bool insertOnFailure = false)
        {
            if (DBConn == null)
                return false;

            try
            {
                if (obj.GetType() != typeOfObject)
                    obj = FixType(obj, typeOfObject);

                // Start a transaction
                DBConn.BeginTransaction();
                
                // Insert
                int count = DBConn.Update(obj, typeOfObject);

                if (count == 0 && insertOnFailure)
                    count = DBConn.Insert(obj, typeOfObject);

                // Insert on failure
                if (count == 0)
                    throw new Exception($"Failed to update entry for {obj}");

                // Error case
                if (count == 0)
                    throw new Exception($"Failed to insert entry for {obj}");

                // Commit on success
                DBConn.Commit();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to add {obj.GetType()} to database: {exc.Message}");

                return false;
            }
            finally
            {
                // If the connection is
                //  still in a transaction,
                //  then the insert must have
                //  failed
                if (DBConn.IsInTransaction)
                    DBConn.Rollback();
            }

            return true;
        }

        private object FixType(object sourceObject, Type typeOfOutput)
        {
            // Network ( Builds from net-layer-associations, network, and layer)
            if (typeOfOutput == typeof(Network))
                return new Network((INetwork)sourceObject);

            // Permission
            else if (typeOfOutput == typeof(Permission))
                return new Permission((IPermission)sourceObject);

            // Member
            else if (typeOfOutput == typeof(Member))
                return new Member((IMember)sourceObject);

            // TypeName
            else if (typeOfOutput == typeof(TypeName))
                return new TypeName((ITypeName)sourceObject);

            // Environmental Setting
            else if (typeOfOutput == typeof(EnvironmentalSetting))
                return new EnvironmentalSetting((IEnvironmentalSetting)sourceObject);

            throw new Exception($"No type available for conversion from: {typeOfOutput}");
        }

        /// <summary>
        /// Attempt a SQL Query
        /// </summary>
        private bool TryQuery<T>(string query, out IEnumerable<T> result, params object[] args)
            where T : class, new()
        {
            result = null;

            if (DBConn == null)
                return false;

            try
            {
                result = DBConn.Query<T>(query, args);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to query: {exc.Message}");

                return false;
            }

            return true;
        }
        #endregion

        #endregion
    }
}
