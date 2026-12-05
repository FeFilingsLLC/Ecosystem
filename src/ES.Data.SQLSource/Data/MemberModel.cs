using Fe.Core.Interfaces;
using ES.Data.SQLSource.Data.SQLTypes;
using System;

namespace ES.Data.SQLSource.Data
{
    public class MemberModel : SQLDataObject, IMember
    {
        #region Properties
        public string MemberID { get; private set; }

        public string Name { get; private set; }

        public string Email { get; private set; }

        public string PasswordHash { get; private set; }
        #endregion

        #region Constructor
        public MemberModel(Member sql)
        {
            MemberID = sql.MemberID;
            Name = sql.Name;
            Email = sql.Email;
            PasswordHash = sql.PasswordHash;
        }

        
        #endregion

        #region Abstract
        protected override Type _getDataType()
        {
            throw new NotImplementedException();
        }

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
