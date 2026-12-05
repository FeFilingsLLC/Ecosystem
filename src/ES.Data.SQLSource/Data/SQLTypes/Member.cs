using Fe.Core.Interfaces;
using ES.Data.SQLSource;
using ES.Engine.Interfaces;
using SQLite;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Data.SQLSource.Data.SQLTypes
{
    public class Member
    {
        #region Properties
        [PrimaryKey]
        public string MemberID { get; set; }
        public string Name { get; set; }
        public string Email { get; set; }
        public string PasswordHash { get; set; }
        #endregion

        #region Constructor
        public Member(IMember member)
        {
            MemberID = member.MemberID;
            Name = member.Name;
            Email = member.Email;
            PasswordHash = member.PasswordHash;
        }

        public Member()
        {
        }
        #endregion
    }
}
