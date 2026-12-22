#if CO_WORKER_USE
using System.Collections.Generic;

namespace GTA.Core
{
    /// <summary>
    /// CO_WORKER_USE only. Built-in copy of the NON-sensitive settings, so the co-worker build works WITHOUT Config\init.ini
    /// (for example when only the single-file exe was handed over). A Config\init.ini next to the exe, if there is one,
    /// still wins (see InitSettings). NEVER put a secret here: API keys live in Credentials\app_credentials.dat,
    /// user logins in Credentials\my_credentials.dat.
    /// Keep in sync with the non-sensitive part of the developer's init.ini (see tools\Pack-CoWorkerConfig.ps1).
    /// </summary>
    internal static class CoWorkerDefaults
    {
        internal static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
        {
            // Box (BoxApiClient.BoxHost / AccountHost). Empty = "https:///..." = "Invalid URI".
            ["box_enterprise_host"] = "suzukimotorcorporation.ent.box.com",
            ["box_account_host"]    = "suzukimotorcorporation.account.box.com",

            // IBM Cloud / Coralogix
            ["ibm_otp_sender_address"]    = "ibmacct@iam.ibm.com",
            ["ibm_account_id"]            = "4346711eb12148798709be1d5be09cb6",
            ["ibm_jp_prod_tenant_id"]     = "3191178c-fe7e-4233-9525-097b37a90f47",
            ["ibm_jp_prod_team_id"]       = "907",
            ["ibm_jp_preprod_tenant_id"]  = "0a56deec-89a6-4f01-b1eb-61749f787dc2",
            ["ibm_jp_preprod_team_id"]    = "4265",
            ["ibm_eu_prod_tenant_id"]     = "5f1ffb43-06df-453f-ac79-35615a52b350",
            ["ibm_eu_prod_team_id"]       = "12181",
            ["ibm_eu_preprod_tenant_id"]  = "5f1ffb43-06df-453f-ac79-35615a52b350",
            ["ibm_eu_preprod_team_id"]    = "55620",

            // Jira
            ["jira_base_url"]       = "https://globalsd.atlassian.net",
            ["jira_common_fields"]  = "customfield_10135,customfield_10137,customfield_10146,customfield_10144",

            ["jira_profile_1_projects"] = "SCOM",
            ["jira_profile_1_title"]    = "INCIDENT FIELDS",
            ["jira_profile_1_fields"]   = "customfield_10964,customfield_10485,customfield_10061,customfield_10073,customfield_10065,customfield_10102,customfield_10075,customfield_10077,customfield_10100,customfield_10068,customfield_10072,customfield_10078,customfield_10080,customfield_10081,customfield_10069,customfield_10091,customfield_10079,customfield_10095,customfield_10087,customfield_10092,customfield_10093,customfield_10088,customfield_10090,customfield_10365,customfield_10451,customfield_10452,customfield_11063,customfield_11237,customfield_11369,customfield_11370,customfield_10107,customfield_10108,customfield_10109,customfield_10110,customfield_10055,customfield_10099,customfield_10060,customfield_10063,customfield_10064,customfield_10066,customfield_10074,customfield_10098,customfield_10130",

            ["jira_profile_2_projects"] = "SCR",
            ["jira_profile_2_title"]    = "CHANGE REQUEST DETAILS",
            ["jira_profile_2_fields"]   = "customfield_10311,customfield_10304,customfield_10485,customfield_10305,parent,components",

            ["jira_profile_default_title"]  = "ENVIRONMENT / DATA",
            ["jira_profile_default_fields"] = "customfield_10147,customfield_10159,customfield_10148,customfield_10161,customfield_10149,customfield_10160,customfield_10150,customfield_10162,customfield_10163,customfield_10412,customfield_10413,customfield_10414",
        };
    }
}
#endif
