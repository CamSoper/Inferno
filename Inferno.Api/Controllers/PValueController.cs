using Microsoft.AspNetCore.Mvc;
using Inferno.Common.Interfaces;
using Inferno.Common.Tuning;

namespace Inferno.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PValueController : ControllerBase
    {

        ISmoker _smoker;

        public PValueController(ISmoker smoker)
        {
            _smoker = smoker;
        }

        // GET api/values
        [HttpGet]
        public ActionResult<int> Get()
        {
            return _smoker.PValue;
        }

        // POST api/values
        [HttpPost]
        public ActionResult Post([FromBody] int value)
        {
            // Out of range used to be clamped silently with a 202, so a typo looked
            // like it worked (INF-27). Say no instead.
            if (value < SmokerTuning.MinPValue || value > SmokerTuning.MaxPValue)
            {
                return BadRequest($"P-value must be between {SmokerTuning.MinPValue} and {SmokerTuning.MaxPValue}.");
            }
            _smoker.PValue = value;
            return Accepted();
        }
    }
}
