using Fe.Core;
using Fe.EC2Manager.Interfaces;
using Grpc.Core;
using ES.Engine.CenterConsole.ViewModels.Base;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Colors = ES.Engine.CenterConsole.ViewModels.Base.Colors;

namespace ES.Engine.CenterConsole.ViewModels
{
    public class EC2ViewModel : BaseViewModel
    {
        #region Members
        IEC2Instance _instance;

        string _cumCost = "0.00";
        string _instanceId = "";
        bool? _isRunning = null;
        Color _runningColorStatus = null;
        string _description = "";
        string _name = "";
        string _state = "";
        string _stateReason = "";
        string _launchTime = "";
        string _cost = "";
        string _publicIpAddress = "";
        private Timer _costPerHourUpdater;
        #endregion

        #region Properties
        public Color RunningColorStatus
        {
            get
            {
                switch (_state.ToLower())
                {
                    case "pending":
                        _runningColorStatus = Colors.GOLDEN_SAND;
                        break;
                    case "running":
                        _runningColorStatus = Colors.TROPICAL_TEAL;
                        break;
                    case "shutting-down":
                        _runningColorStatus = Colors.CONCRETE_GRAY;
                        break;
                    case "Terminated":
                        _runningColorStatus = Colors.CORAL_REEF;
                        break;
                    case "Stopping":
                        _runningColorStatus = Colors.SUNSET_GLOW;
                        break;
                    case "Stopped":
                        _runningColorStatus = Colors.FOAMY_WHITE;
                        break;
                    default:
                        _runningColorStatus = IsRunning ? Colors.TROPICAL_TEAL : Colors.CORAL_REEF;
                        break;
                }

                return _runningColorStatus;
            }
            set => SetProperty(ref _runningColorStatus, value);
        }

        public string InstanceId
        {
            get
            {
                if (string.IsNullOrEmpty(_instanceId))
                    _instanceId = _instance.Identifier;

                return _instanceId;
            }
            set => SetProperty(ref _instanceId, value);
        }

        public bool IsRunning
        {
            get
            {
                if (_isRunning == null)
                    _isRunning = _instance.IsRunning;

                return _isRunning.Value;
            }
            set => SetProperty(ref _isRunning, value);
            
        }

        public string Description
        {
            get
            {
                if (string.IsNullOrEmpty(_description))
                    _description = _instance.Description;

                return _description;
            }
            set => SetProperty(ref _description, value);
        }

        public string Name
        {
            get
            {
                if (string.IsNullOrEmpty(_name))
                    _name = _instance.Name;

                return _name;
            }
            set => SetProperty(ref _name, value);
        }

        public string State
        {
            get
            {
                if (String.IsNullOrEmpty(_state))
                    _state = _instance.State;

                return _state;
            }
            set => SetProperty(ref _state, value);
            
        }

        public string StateReason
        {
            get
            {
                if (string.IsNullOrEmpty(_stateReason))
                    _stateReason = _instance.StateReason;

                return _stateReason;
            }
            set => SetProperty(ref _stateReason, value);
        }

        public string LaunchTime
        {
            get
            {
                if (string.IsNullOrEmpty(_launchTime))
                    _launchTime = _instance.LaunchTime.ToString("g");

                return _launchTime;
            }
            set => SetProperty(ref _launchTime, value);
        }

        public string Cost
        {
            get
            {
                if (string.IsNullOrEmpty(_cost))
                    _cost = _instance.Cost;

                return _cost;
            }
            set => SetProperty(ref _cost, value);
        }

        public string PublicIpAddress
        {
            get
            {
                if (string.IsNullOrEmpty(_publicIpAddress))
                    _publicIpAddress = _instance.PublicIpAddress;

                return _publicIpAddress;
            }
            set => SetProperty(ref _publicIpAddress, value);
        }

        public string CumulativeCost
        {
            get
            {
                string cumCostRep = "";

                try
                {
                    DateTime now = DateTime.Now;
                    DateTime launchTime = _instance.LaunchTime;

                    TimeSpan timeSpan = now - launchTime;
                    double hours = timeSpan.TotalHours;

                    double dph = double.Parse(_instance.Cost.Split('/')[0].Replace("$", ""));
                    double cost = dph * hours;

                    cumCostRep = cost.ToString("0.00");
                    cumCostRep = cumCostRep.Replace(",", "");
                }
                catch (Exception exc)
                {
                    Logging.Error("Unable to create cumulative cost representation");
                }

                return cumCostRep;
            }
            set => SetProperty(ref _cumCost, value);
        }

        public ObservableCollection<KeyValuePair<string, string>> Tags { get; set; } = new ObservableCollection<KeyValuePair<string, string>>();
        #endregion

        #region Command
        public ICommand StartInstanceCommand => new Command((x) => StartInstance(x));
        public ICommand StopInstanceCommand => new Command((x) => StopInstance(x));
        #endregion

        #region Constructor
        public EC2ViewModel(BaseViewModel parent, IEC2Instance instance) : base(parent)
        {
            _instance = instance;
            _instance.PropertyChanged += HandlePropertyChanged;

            foreach (KeyValuePair<string, string> kvp in _instance.Tags)
                Tags.Add(kvp);

            // Attempt to align with the second
            var delay = TimeSpan.FromMilliseconds(1000 - DateTime.Now.Millisecond);

            // Create a timer to update the cumulative cost
            _costPerHourUpdater = new Timer((x) =>
            {
                CumulativeCost = null;
            }, null, delay, TimeSpan.FromSeconds(1));
        }

        ~EC2ViewModel()
        {
            if (_instance != null)
                _instance.PropertyChanged -= HandlePropertyChanged;
        }
        #endregion

        #region Methods
        private void StartInstance(object arg)
        {
            string instanceId = (string)arg;

            ((EC2ManagerViewModel)Parent).Manager.StartInstance(instanceId);
        }

        private void StopInstance(object arg)
        {
            string instanceId = (string)arg;

            ((EC2ManagerViewModel)Parent).Manager.KillInstance(instanceId);
        }

        private void HandlePropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            switch(args.PropertyName)
            {
                case "IsRunning":
                    IsRunning = _instance.IsRunning;
                    break;
                case "State":
                    State = _instance.State;

                    // Associate running color
                    //  status
                    RunningColorStatus = null;
                    break;
                case "Description":
                    Description = _instance.Description;
                    break;
                case "Name":
                    Name = _instance.Name;
                    break;
                case "Cost":
                    Cost = _instance.Cost;
                    break;
                case "LaunchTime":
                    LaunchTime = _instance.LaunchTime.ToString("g");
                    break;
                case "StateReason":
                    StateReason = _instance.StateReason;
                    break;
                case "PublicIpAddress":
                    PublicIpAddress = _instance.PublicIpAddress;
                    break;
                case "Tags":
                    Tags.Clear();
                    foreach (KeyValuePair<string, string> kvp in _instance.Tags)
                        Tags.Add(kvp);
                    break;
                default:
                    break;
            }
        }
        #endregion
    }
}
