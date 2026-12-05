using Fe.Core.Interfaces;
using ES.Engine.Interfaces;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Data.SQLSource.Data
{
    public class TypeNameModel : SQLDataObject, ITypeName
    {
        #region Properties
        public string TypeNameID { get; private set; }

        public string TypeNameMapping { get; private set; }
        #endregion

        #region Constructor
        internal TypeNameModel(TypeName sqlObj)
        {
            TypeNameID = sqlObj.TypeNameID;
            TypeNameMapping = sqlObj.TypeNameMapping;
        }
        #endregion

        #region Abstract
        protected override Type _getDataType() => typeof(ITypeName);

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
