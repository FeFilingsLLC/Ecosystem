using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.LLM;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class LLMConnectionViewModel : LLMProxyAccessBase
    {
        #region Members
        LLMConnection _vLLMConnection = null;
        string _model = string.Empty;
        string _apiKey = string.Empty;
        string _url = string.Empty;
        #endregion

        #region Properties
        public string ID => _vLLMConnection.Id;
        public string Model
        {
            get => _model;
            set => SetProperty(ref _model, value);
        }
        public string APIKey
        {
            get => _apiKey;
            set => SetProperty(ref _apiKey, value);
        }
        public string Url
        {
            get => _url;
            set => SetProperty(ref _url, value);
        }
        #endregion

        #region Constructor
        public LLMConnectionViewModel(BaseViewModel parent, LLMConnection vLLMConnection) : base(parent)
        {
            _vLLMConnection = vLLMConnection;

            _apiKey = _vLLMConnection.Apikey;
            _model = _vLLMConnection.Model;
            _url = _vLLMConnection.Url;
        }
        #endregion

        #region Methods

        #endregion
    }
}
