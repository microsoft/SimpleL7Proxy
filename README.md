# SimpleL7Proxy

AI backends are unlike other internet services: 429's are normal, unstable regions are expected, costs can quickly overrun budgets, models eventually reach end of life status, poorly coded applications can trigger cascading failures, etc.. The list is never ending.

Depending on whether you are serving live users, high-priority business workflows, or low-priority background jobs, you will need visibility and control over when, where, and how your traffic is fulfilled. 

You can account for this by either build custom logic in **every** application or you can build into your infrastructure by using the **SimpleL7Proxy**.  

The questions below are the ones most teams ask when deciding whether the **SimpleL7Proxy** fits their architecture. 

<table><tr>
<td style="border: thin white line"><a href="https://www.youtube.com/watch?v=sHvhYOcZa7o"><img src="docs/img/SimpleL7Proxy.png" alt="Watch the video" width="480"></a></td>
<td><a href="https://youtu.be/-2j1-Ku9TkY"><img src="docs/img/Chargeback.png" alt="Watch the video" width="480"></a></td>
</tr></table>

## Where do you want to start?

<table>
<tr>
<td width="33%" valign="top">

### [🔍 Understand the proxy](docs/concepts/README.md)
Architecture, components, and how requests flow end to end.

**For:** architects and evaluators deciding whether to adopt.

</td>
<td width="33%" valign="top">

### [🚀 Get it running](docs/getting-started/README.md)
Deploy to Azure Container Apps with the prebuilt package. For local development, see [Developer Getting Started](docs/getting-started-developer/README.md).

**For:** operators and developers doing a first deployment.

</td>
<td width="33%" valign="top">

### [⚙️ Configure backends and settings](docs/how-to/README.md)
Environment variables, host setup, load balancing, and hot-reload settings.

**For:** operators tuning a running deployment.

</td>
</tr>
<tr>
<td width="33%" valign="top">

### [🧪 Try a proof of concept](docs/pocs/README.md)
Run guided scenarios for failover, priority routing, chargeback, and security.

**For:** engineers validating behavior or preparing a demo.

</td>
<td width="33%" valign="top">

### [🔧 Diagnose a problem](docs/troubleshooting/README.md)
Find your symptom — 429s, 503s, a stuck circuit breaker, async not completing — and fix it fast.

**For:** anyone debugging broken or unexpected behavior.

</td>
<td width="33%" valign="top">

### [💻 Develop and contribute](docs/contributing/README.md)
Run from source, understand the internals, and contribute changes.

**For:** developers building on or contributing to the proxy.

</td>
</tr>
</table>

---

> **Not sure where to start?** Run the [Failover POC](docs/pocs/failover.md) first. It demonstrates the core retry behavior and makes the architecture concrete before you read anything else.

> **Looking for the full documentation index?** See the [Documentation hub](docs/README.md).
