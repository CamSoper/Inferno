using Inferno.Common.Interfaces;
using Inferno.Common.Tuning;
using Microsoft.AspNetCore.Mvc;

namespace Inferno.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class SetpointController : ControllerBase
    {

        ISmoker _smoker;

        public SetpointController(ISmoker smoker)
        {
            _smoker = smoker;
        }

        // GET api/values
        [HttpGet]
        public ActionResult<int> Get()
        {
            return _smoker.SetPoint;
        }

        // POST api/values
        [HttpPost]
        public ActionResult Post([FromBody] int value)
        {
            // Out of range used to be clamped silently with a 202, so a typo looked
            // like it worked (INF-27). Say no instead.
            if (value < SmokerTuning.MinSetPoint || value > SmokerTuning.MaxSetPoint)
            {
                return BadRequest($"Setpoint must be between {SmokerTuning.MinSetPoint} and {SmokerTuning.MaxSetPoint}.");
            }
            _smoker.SetPoint = value;
            return Accepted();
        }
    }
}
