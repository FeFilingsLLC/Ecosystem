using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.Routine;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class ScheduleViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private bool _repeats = false;
        private string _cronExpression = string.Empty;

        private Schedule _schedule;
        #endregion

        #region Properties
        public Proto.Routine.Schedule Schedule => _schedule;

        public bool Repeats
        {
            get => _repeats;
            set => SetProperty(ref _repeats, value);
        }

        public string CronExpression
        {
            get => _cronExpression;
            set => SetProperty(ref _cronExpression, value);
        }
        #endregion

        #region Constructor
        public ScheduleViewModel(BaseViewModel parent) : base(parent)
        {
            if (parent is RoutineViewModel routineVM)
            {
                _schedule = routineVM.Routine.Schedule;

                _repeats = _schedule.Repeats;
                _cronExpression = _schedule.Cron;
            }
            else
                throw new Exception("Tried to create schedule view model with incorrect parent of type: " + parent.GetType().FullName);
        }
        #endregion

        #region Methods
        public override bool SaveChanges()
        {
            try
            {
                Schedule.Repeats = _repeats;
                Schedule.Cron = _cronExpression;

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error("Error saving schedule", exc);
                return false;
            }
        }
        public override bool UndoChanges()
        {
            try
            {
                _repeats = Schedule.Repeats;
                _cronExpression = Schedule.Cron;
            }
            catch (Exception exc)
            {
                Logging.Error("Error undoing changes to schedule", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
