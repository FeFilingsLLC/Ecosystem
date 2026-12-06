using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using ES.Data.SQLSource.Data.SQLTypes;
using ES.Engine.Interfaces;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Data.SQLSource.Data
{
    public class PermissionModel : SQLDataObject, IPermission
    {
        #region Properties
        public string PermissionID { get; private set; }

        public string Description { get; private set; }

        public Type DataType => throw new NotImplementedException();

        public object DataValue => throw new NotImplementedException();

        public string SerializedOutput => throw new NotImplementedException();
        #endregion

        #region Constructor
        internal PermissionModel(Permission sqlObj)
        {
            PermissionID = sqlObj.PermissionID;
            Description = sqlObj.Description;
        }

        protected override Type _getDataType() => typeof(IPermission);
        #endregion

        #region Abstract
        protected override bool _getSerializedOutput(out string output)
        {
            throw new NotImplementedException();
        }

        protected override bool _deserialize(string input)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
