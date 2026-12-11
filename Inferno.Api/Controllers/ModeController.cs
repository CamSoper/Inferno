using Inferno.Common.Interfaces;
using Inferno.Common.Models;
using Microsoft.AspNetCore.Mvc;

namespace Inferno.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class ModeController : ControllerBase
    {
        ISmoker _smoker;

        public ModeController(ISmoker smoker)
        {
            _smoker = smoker;
        }

        [HttpGet]
        public ActionResult<string> Get()
        {
            return _smoker.Mode.ToString();
        }

        /// <summary>
        /// Sets the mode by name ("Smoke", any case). Numbers are refused (400): they
        /// used to parse into modes nothing handles (INF-1). A mode change the smoker
        /// won't make right now (Ready on a hot grill, cooking from Error) is a 403.
        /// </summary>
        [HttpPost]
        public ActionResult Post([FromBody] string value)
        {
            if (!SmokerModeParser.TryParse(value, out SmokerMode newMode))
            {
                return BadRequest();
            }

            if (!_smoker.SetMode(newMode))
            {
                return StatusCode(403);
            }
            return Accepted();
        }
    }
}
