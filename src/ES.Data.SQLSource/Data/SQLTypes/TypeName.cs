using Fe.Core.Interfaces;
using SQLite;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Data.SQLSource.Data
{
    public class TypeName
    {
        #region Properties
        [PrimaryKey]
        public string TypeNameID { get; set; }
        public string TypeNameMapping { get; set; }
        #endregion

        #region Constructor
        public TypeName(ITypeName typeName)
        {
            TypeNameID = typeName.TypeNameID;
            TypeNameMapping = typeName.TypeNameMapping;
        }

        public TypeName()
        {
        }
        #endregion
    }
}
