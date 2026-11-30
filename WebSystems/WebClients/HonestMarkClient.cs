using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Security.Cryptography.X509Certificates;
using Cryptography.WinApi;
using Newtonsoft.Json;
using ConfigSet.Configs;

namespace WebSystems.WebClients
{
    public class HonestMarkClient : WebClientSingleInstance<HonestMarkClient>
    {
        private ServiceManager _webService;
        private X509Certificate2 _certificate;
        private bool _isUuidToken = true;
        private string _token;

        private HonestMarkClient() : base()
        {
            if (Config.GetInstance().ProxyEnabled)
                _webService = new ServiceManager(Config.GetInstance().ProxyAddress,
                    Config.GetInstance().ProxyUserName,
                    Config.GetInstance().GetProxyPassword());
            else
                _webService = new ServiceManager();
        }

        public new static HonestMarkClient GetInstance()
        {
            if (_instance == null)
                _instance = new HonestMarkClient();

            return _instance;
        }

        public bool Authorization(X509Certificate2 certificate, string emchdOrgInn = null)
        {
            HonestMarkTokenCache cache;

            if(!string.IsNullOrEmpty(emchdOrgInn))
                cache = new HonestMarkTokenCache().Load($"{emchdOrgInn}_{certificate.Thumbprint}");
            else
                cache = new HonestMarkTokenCache().Load(certificate.Thumbprint);

            if (cache?.Token != null && cache?.TokenExpirationDate > DateTime.Now)
            {
                _token = cache.Token;
                _certificate = certificate;
                return true;
            }

            var authData = _webService.GetRequest<Models.AuthData>($"{Properties.Settings.Default.UrlAddressHonestMark}/auth/key");

            var crypto = new WinApiCryptWrapper(certificate);

            byte[] signedData = Encoding.UTF8.GetBytes(authData.Data);
            var signature = crypto.Sign(signedData, false);

            var authRequest = new Models.AuthRequest
            {
                Uid = authData.Uid,
                Data = Convert.ToBase64String(signature),
                UnitedToken = _isUuidToken
            };

            if (!string.IsNullOrEmpty(emchdOrgInn))
                authRequest.Inn = emchdOrgInn;

            var authRequestJson = JsonConvert.SerializeObject(authRequest);

            var result = _webService.PostRequest<Models.AuthResult>($"{Properties.Settings.Default.UrlAddressHonestMark}/auth/simpleSignIn",
                authRequestJson, null, "application/json");

            if (result.ErrorMessage != null)
                throw new Exception($"Произошла ошибка с кодом {result.ErrorCode}:{result.ErrorMessage} /nОписание:{result.Description}");

            if (string.IsNullOrEmpty(result.Token) && string.IsNullOrEmpty(result.UuidToken))
                throw new Exception("Не удалось получить токен авторизации.");

            if(_isUuidToken && !string.IsNullOrEmpty(result.UuidToken))
                _token = result.UuidToken;
            else
                _token = result.Token;

            cache = new HonestMarkTokenCache()
            {
                Token = _token,
                TokenCreationDate = DateTime.Now,
                TokenExpirationDate = DateTime.Now.AddHours(10)
            };

            if(!string.IsNullOrEmpty(emchdOrgInn))
                cache.Save(cache, $"{emchdOrgInn}_{certificate.Thumbprint}");
            else
                cache.Save(cache, certificate.Thumbprint);

            _certificate = certificate;

            return true;
        }

        public string CreateDocument(ProductGroupsEnum productGroup, DocumentFormatsEnum documentFormat, string codeDocType, Models.IDocument documentData)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var crypto = new WinApiCryptWrapper(_certificate);

            var productGroupStr = enumUtil.GetEnumMemberAttrValue(productGroup);
            var documentFormatStr = enumUtil.GetEnumMemberAttrValue(documentFormat);

            var documentAsJson = JsonConvert.SerializeObject(documentData);
            var documentDataBytes = Encoding.UTF8.GetBytes(documentAsJson);
            var signature = crypto.Sign(documentDataBytes, true);

            var documentCreateRequestData = new Models.DocumentCreateRequest()
            {
                DocumentFormat = documentFormatStr,
                ProductDocument = Convert.ToBase64String(documentDataBytes),
                Signature = Convert.ToBase64String(signature),
                Type = codeDocType
            };
            var documentCreateRequestAsJson = JsonConvert.SerializeObject(documentCreateRequestData);

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var url = $"{Properties.Settings.Default.UrlAddressHonestMark}/lk/documents/create?pg={productGroupStr}";
            var result = _webService.PostRequest(url, documentCreateRequestAsJson,
                null, "application/json", authData);

            var resultStatus = _webService.GetStatusCode();

            if (resultStatus != "200" && resultStatus != "201")
            {
                var error = JsonConvert.DeserializeObject<Models.DocumentCreateResponse>(result);

                throw new Exception($"Произошла ошибка с кодом {resultStatus}:\n" +
                    $"Описание ошибки: {error?.ErrorMessage ?? ""}");
            }

            return result;
        }

        public Models.MarkCodeInfo[] GetMarkCodesInfo(ProductGroupsEnum productGroup, string[] markCodes)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            string productGroupStr;

            if (productGroup == ProductGroupsEnum.None)
                productGroupStr = String.Empty;
            else
            {
                var enumUtil = new UtilitesLibrary.Service.EnumUtil();
                productGroupStr = $"?pg={enumUtil.GetEnumMemberAttrValue(productGroup)}";
            }

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var markCodesAsJson = JsonConvert.SerializeObject(markCodes);

            var markCodesInfos = _webService.PostRequest<Models.MarkCodeInfo[]>($"{Properties.Settings.Default.UrlAddressHonestMark}/cises/info{productGroupStr}",
                markCodesAsJson, null, "application/json", authData);

            return markCodesInfos;
        }

        public string[] GetAggregatedCodes(ProductGroupsEnum productGroup, string[] transportCodes)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            string productGroupStr;

            if (productGroup == ProductGroupsEnum.None)
                productGroupStr = String.Empty;
            else
            {
                var enumUtil = new UtilitesLibrary.Service.EnumUtil();
                productGroupStr = $"?pg={enumUtil.GetEnumMemberAttrValue(productGroup)}";
            }

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var markCodesAsJson = JsonConvert.SerializeObject(transportCodes);

            var aggregateMarkedCodes = _webService.PostRequest<Models.Cis>($"{Properties.Settings.Default.UrlAddressHonestMark}/cises/aggregated/list{productGroupStr}",
                markCodesAsJson, null, "application/json", authData);

            IEnumerable<Models.Cis> cises = new List<Models.Cis>(new Models.Cis[] { aggregateMarkedCodes });
            var cis = aggregateMarkedCodes.Cises.FirstOrDefault(c => (c.Value?.Count() ?? 0) == 0);

            while(cises.All(c => c.Cises.All(d => (d.Value?.Count() ?? 0) > 0)))
            {
                cises = cises.SelectMany(c => c.Cises.Select(d => 
                {
                    if (d.Value is Newtonsoft.Json.Linq.JObject)
                        return d.Value.ToObject<Models.Cis>();
                    else if (d.Value is Newtonsoft.Json.Linq.JArray)
                    {
                        var obj = ((Newtonsoft.Json.Linq.JArray)d.Value).FirstOrDefault();

                        if (obj?.Type == Newtonsoft.Json.Linq.JTokenType.String)
                        {
                            var res = new Dictionary<string, Newtonsoft.Json.Linq.JToken>();
                            foreach (var val in (Newtonsoft.Json.Linq.JArray)d.Value)
                            {
                                res.Add(val.ToObject<string>(), null);
                            }
                            return new Models.Cis
                            {
                                Cises = res
                            };
                        }
                        else
                            return obj.ToObject<Models.Cis>();
                    }
                    else
                        return null;
                })).Where(c => c != null);
            }

            return cises.SelectMany(c => c.Cises.Keys).ToArray();
        }

        public async Task<string[]> GetAggregatedCodesAsync(ProductGroupsEnum productGroup, string[] transportCodes)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            string productGroupStr;

            if (productGroup == ProductGroupsEnum.None)
                productGroupStr = String.Empty;
            else
            {
                var enumUtil = new UtilitesLibrary.Service.EnumUtil();
                productGroupStr = $"?pg={enumUtil.GetEnumMemberAttrValue(productGroup)}";
            }

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var markCodesAsJson = JsonConvert.SerializeObject(transportCodes);

            var task = _webService.PostRequestAsync<Models.Cis>($"{Properties.Settings.Default.UrlAddressHonestMark}/cises/aggregated/list{productGroupStr}",
                markCodesAsJson, null, "application/json", authData);
            var aggregateMarkedCodes = await task;

            IEnumerable<Models.Cis> cises = new List<Models.Cis>(new Models.Cis[] { aggregateMarkedCodes });
            var cis = aggregateMarkedCodes.Cises.FirstOrDefault(c => (c.Value?.Count() ?? 0) == 0);

            while (cises.All(c => c.Cises.All(d => (d.Value?.Count() ?? 0) > 0)))
            {
                cises = cises.SelectMany(c => c.Cises.Select(d => 
                {
                    if (d.Value is Newtonsoft.Json.Linq.JObject)
                        return d.Value.ToObject<Models.Cis>();
                    else if (d.Value is Newtonsoft.Json.Linq.JArray)
                    {
                        var obj = ((Newtonsoft.Json.Linq.JArray)d.Value).FirstOrDefault();

                        if (obj?.Type == Newtonsoft.Json.Linq.JTokenType.String)
                        {
                            var res = new Dictionary<string, Newtonsoft.Json.Linq.JToken>();
                            foreach (var val in (Newtonsoft.Json.Linq.JArray)d.Value)
                            {
                                res.Add(val.ToObject<string>(), null);
                            }
                            return new Models.Cis
                            {
                                Cises = res
                            };
                        }
                        else
                            return obj.ToObject<Models.Cis>();
                    }
                    else
                        return null;
                }));
            }

            return cises.SelectMany(c => c.Cises.Keys).ToArray();
        }

        public Models.DocumentInfo GetDocumentInfo(ProductGroupsEnum productGroup, string docId)
        {
            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var productGroupStr = enumUtil.GetEnumMemberAttrValue(productGroup);

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var docInfo = _webService.GetRequest<Models.DocumentInfo[]>($"{Properties.Settings.Default.UrlAddressHonestMarkNewVersion}/doc/{docId}/info?pg={productGroupStr}", authData);

            return docInfo?.FirstOrDefault();
        }

        public Models.DocumentEdoProcessResultInfo GetEdoDocumentProcessInfo(string docId)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var docInfo = _webService.GetRequest<Models.DocumentEdoProcessResultInfo>($"{Properties.Settings.Default.UrlAddressHonestMark}/documents/edo/tpr/ud?fileId={docId}", authData);

            return docInfo;
        }

        public string GetEdoIdByInn(string inn)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации в Честном знаке. Не определён токен либо сертификат пользователя.");

            if(string.IsNullOrEmpty(inn))
                throw new Exception("Не задан ИНН организации.");

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var orgEdoId = _webService.GetRequest($"{Properties.Settings.Default.UrlAddressHonestMark}/edo/inn/{inn}");
            return orgEdoId;
        }

        public Models.ProductSearchResult SearchGtin(List<string> gtins)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var gtinsStr = string.Join(";", gtins);
            var result = _webService.GetRequest<Models.ProductSearchResult>($"{Properties.Settings.Default.UrlAddressHonestMark}/nk/product?gtins={gtinsStr}", authData);
            return result;
        }

        public List<Models.ProductInfo> GetGtinInfo(List<string> gtins)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            int block = 1000;
            int position = 0;

            var resultList = new List<Models.ProductInfo>();

            while (position < gtins.Count)
            {
                int length = gtins.Count - position > block ? block : gtins.Count - position;
                var gtinsStr = "{" + $"\"gtins\":[\"{string.Join("\",\"", gtins.Skip(position).Take(length))}\"]" + "}";
                var result = _webService.PostRequest<Models.Base.SearchResult<Models.ProductInfo>>($"{Properties.Settings.Default.UrlAddressHonestMarkNewVersion}/product/info",
                    gtinsStr, null, "application/json", authData);

                if (!string.IsNullOrEmpty(result.ErrorCode))
                    throw new Exception($"Произошла ошибка с кодом {result.ErrorCode}");

                if (result.Results != null)
                    resultList.AddRange(result.Results);

                position += block;
            }
            return resultList;
        }

        public List<Models.TnVedInfo> GetTnVedsListForProductGroups(List<ProductGroupsEnum> productGroups)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var productGroupsStr = productGroups.Select(productGroup => enumUtil.GetEnumMemberAttrValue(productGroup));

            var resultList = new List<Models.TnVedInfo>();
            int page = 0;
            Models.TnVedsListResponse result = null;

            do
            {
                var request = new Models.TnVedsListRequest
                {
                    ProductGroups = productGroupsStr.ToArray(),
                    Limit = 1000,
                    Page = page
                };

                var requestJson = JsonConvert.SerializeObject(request);

                result = _webService.PostRequest<Models.TnVedsListResponse>($"{Properties.Settings.Default.UrlAddressHonestMarkNewVersion}/tn-ved/search",
                    requestJson, null, "application/json", authData);

                if (result != null)
                    resultList.AddRange(result.TnVeds);

                page++;
            }
            while (!(result?.Last ?? true));

            return resultList;
        }

        public List<Models.TnVedInfo> GetTnVedsList(List<string> tnVeds)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var resultList = new List<Models.TnVedInfo>();
            int page = 0;
            Models.TnVedsListResponse result = null;

            do
            {
                var request = new Models.TnVedsListRequest
                {
                    TnVeds = tnVeds.ToArray(),
                    Limit = 1000,
                    Page = page
                };

                var requestJson = JsonConvert.SerializeObject(request);

                result = _webService.PostRequest<Models.TnVedsListResponse>($"{Properties.Settings.Default.UrlAddressHonestMarkNewVersion}/tn-ved/search",
                    requestJson, null, "application/json", authData);

                if (result != null)
                    resultList.AddRange(result.TnVeds);

                page++;
            }
            while (!(result?.Last ?? true));

            return resultList;
        }
    }
}
