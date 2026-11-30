using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ConfigSet.Configs;
using System.Security.Cryptography.X509Certificates;
using Diadoc.Api.Proto.Events;
using Diadoc.Api.Proto.Docflow;
using Diadoc.Api.Proto.Documents;
using Diadoc.Api.Proto;
using Diadoc.Api;

namespace WebSystems.WebClients
{
    public class DiadocEdoClient : WebClientSingleInstance<DiadocEdoClient>
    {
        private readonly Config _config = Config.GetInstance();
        private DiadocHttpApi _api;
        private X509Certificate2 _certificate;
        private DiadocEdoTokenCache _cache;
        private static readonly object syncRoot = new object();
        private string _authToken => _cache.Token ?? "";
        private string _actualBoxId;
        private string _actualBoxIdGuid;
        private string _orgCertInn;

        /// <summary>
		/// Истёк ли токен аутентификации
		/// </summary>
		public bool IsTokenExpired => _cache?.TokenExpirationDate < DateTime.Now;

        private DiadocEdoClient() : base()
        {
            var hClient = new Diadoc.Api.Http.HttpClient(Properties.Settings.Default.DiadocApiUrl);
            // если edo хочет ходить через прокси - пусть будет так
            if (_config.ProxyEnabled)
            {
                hClient.SetProxyUri("http://" + _config.ProxyAddress);
                hClient.UseSystemProxy = false;
                hClient.SetProxyCredentials(new System.Net.NetworkCredential(
                    _config.ProxyUserName,
                    _config.GetProxyPassword()
                ));
            }

            _api = new DiadocHttpApi(_config.DiadocApiId, hClient, new Diadoc.Api.Cryptography.WinApiCrypt());
        }

        public new static DiadocEdoClient GetInstance()
        {
            if (_instance == null)
                _instance = new DiadocEdoClient();

            return _instance;
        }

        public Message SendXmlDocument(string senderOrgId,
            string recipientOrgId,
            bool isOurRecipient,
            DocumentAttachment documentAttachment = null)
        {
            OrganizationList myOrganizations = CallApiSafe(new Func<OrganizationList>(() => _api.GetMyOrganizations(_authToken, false)));

            if ((myOrganizations?.Organizations?.Count ?? 0) == 0)
                throw new Exception("Не найдены свои организации по токену.");

            var senderOrganization = myOrganizations.Organizations.FirstOrDefault(o => o.OrgId == senderOrgId);

            if (senderOrganization == null)
                throw new Exception($"Не найдена организация с ID отправителя {senderOrgId}");

            Organization recipientOrganization;

            if (isOurRecipient)
            {
                recipientOrganization = myOrganizations.Organizations.FirstOrDefault(o => o.OrgId == recipientOrgId);

                if (recipientOrganization == null)
                    throw new Exception($"Не найдена своя организация-отправитель с ID {recipientOrgId}");
            }
            else
            {
                var senderBoxIdGuid = senderOrganization?.Boxes?.FirstOrDefault()?.BoxIdGuid;
                var counteragents = GetKontragents(senderBoxIdGuid);

                counteragents = counteragents.Where(c => c.Organization?.OrgId == recipientOrgId)?
                    .ToList() ?? new List<Counteragent>();

                if (counteragents.Count == 0)
                    throw new Exception("Не найдены контрагенты");

                var counteragent = counteragents.First();

                if (counteragent?.Organization == null)
                    throw new Exception("Не найдена организация");

                recipientOrganization = counteragent.Organization;
            }

            var messageToPost = new MessageToPost
            {
                FromBoxId = senderOrganization.Boxes.First().BoxId,
                ToBoxId = recipientOrganization.Boxes.First().BoxId
            };

            messageToPost.DocumentAttachments.Add(documentAttachment);
            return CallApiSafe(new Func<Message>(() => { return _api.PostMessage(_authToken, messageToPost); }));
        }

        public MessagePatch SendPatchRecipientXmlDocument(string messageId, int docType, RecipientTitleAttachment recipientAttachment)
        {
            var messageToPost = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            messageToPost.RecipientTitles.Add(recipientAttachment);

            return CallApiSafe(new Func<MessagePatch>(() => { return _api.PostMessagePatchV4(_authToken, messageToPost); }));
        }

        public MessagePatch SendPatchRecipientXmlDocument(string messageId, int docType, RecipientTitleAttachment recipientAttachment, string boxId, X509Certificate2 certificate)
        {
            var messageToPost = new MessagePatchToPostV2
            {
                BoxId = boxId,
                MessageId = messageId
            };

            messageToPost.RecipientTitles.Add(recipientAttachment);

            try
            {
                var api = new DiadocHttpApi(_config.DiadocApiId, _api.HttpClient, new Diadoc.Api.Cryptography.WinApiCrypt());
                var token = (string)CallApiSafe(new Func<object>(() => api.Authenticate(certificate.RawData)));

                var cache = new DiadocEdoTokenCache().Load(certificate.Thumbprint);

                if (cache == null || cache?.TokenExpirationDate < DateTime.Now)
                {
                    cache = new DiadocEdoTokenCache(token, $"Certificate, Serial Number {certificate.SerialNumber}", "");
                    cache.Save(cache, certificate.Thumbprint);
                }

                return CallApiSafe(new Func<MessagePatch>(() => { return api.PostMessagePatchV4(token, messageToPost); }));
            }
            finally
            {
                Authenticate(_certificate, _orgCertInn);
            }
        }

        public MessagePatch SendPatchSignedDocument(string messageId, string parentEntityId, byte[] signature, PowerOfAttorneyToPost powerOfAttorney = null)
        {
            var messageToPost = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            var documentSignature = new DocumentSignature
            {
                ParentEntityId = parentEntityId,
                Signature = signature
            };

            if (powerOfAttorney != null)
                documentSignature.PowerOfAttorney = powerOfAttorney;

            messageToPost.AddSignature(documentSignature);

            return CallApiSafe(new Func<MessagePatch>(() => { return _api.PostMessagePatchV4(_authToken, messageToPost); }));
        }

        public List<Counteragent> GetKontragents(string boxId = null)
        {
            CounteragentList list;

            List<Counteragent> result = new List<Counteragent>();

            string currentIndexKey = null;

            do
            {
                if (string.IsNullOrEmpty(boxId))
                {
                    OrganizationList MyOrganizations = CallApiSafe(new Func<OrganizationList>(() => _api.GetMyOrganizations(_authToken, false)));
                    Organization myOrganization = MyOrganizations.Organizations.First();

                    boxId = myOrganization?.Boxes?.FirstOrDefault()?.BoxIdGuid ?? _actualBoxId.Substring(0, _actualBoxId.IndexOf('@'));
                }

                list = CallApiSafe(new Func<CounteragentList>(() => { return _api.GetCounteragentsV3(_authToken, boxId, "IsMyCounteragent", currentIndexKey); }));

                currentIndexKey = null;

                if(list?.Counteragents != null)
                {
                    result.AddRange(list.Counteragents.Where(l => l.Organization?.Inn != null && !result
                    .Exists(r => r.Organization.Inn == l.Organization.Inn && r.Organization.Kpp == l.Organization.Kpp)));

                    if (list.Counteragents.Count >= 100)
                        currentIndexKey = list.Counteragents.Last().IndexKey;
                }
            }
            while (!string.IsNullOrEmpty(currentIndexKey));

            return result;
        }

        public Organization GetMyOrganizationByInnKpp(string inn, string kpp = null)
        {
            OrganizationList myOrganizations = CallApiSafe(new Func<OrganizationList>(() => _api.GetMyOrganizations(_authToken, false)));

            Organization organization;

            if (!string.IsNullOrEmpty(kpp))
                organization = myOrganizations.Organizations.FirstOrDefault(o => o.Inn == inn && o.Kpp == kpp);
            else
                organization = myOrganizations.Organizations.FirstOrDefault(o => o.Inn == inn);

            return organization;
        }

        public List<DocflowEventV4> GetEvents(DateTime fromDate, DateTime? toDate = null)
        {
            var request = new GetDocflowEventsRequest
            {
                Filter = new TimeBasedFilter
                {
                    FromTimestamp = new Timestamp(fromDate.Ticks)
                },
                AfterIndexKey = null
            };

            if (toDate != null)
                request.Filter.ToTimestamp = new Timestamp(toDate.Value.Ticks);

            var eventsResponse = CallApiSafe(new Func<GetDocflowEventsResponseV4>(() => _api.Docflow.GetDocflowEventsV4(_authToken, _actualBoxId, request)));
            var events = eventsResponse.Events;

            return events;
        }

        public List<DocumentWithDocflowV4> GetEvents(string messageId, string entityId, bool includedContent = false)
        {
            var requests = new GetDocflowBatchRequest
            {
                Requests =
                {
                    new GetDocflowRequest
                    {
                        DocumentId = new DocumentId(messageId, entityId),
                        InjectEntityContent = includedContent
                    }
                }
            };

            var eventsResponse = CallApiSafe(new Func<GetDocflowBatchResponseV4>(() => _api.Docflow.GetDocflowsV4(_authToken, _actualBoxId, requests)));
            var events = eventsResponse.Documents;

            return events;
        }

        public Document GetDocument(string messageId, string entityId)
        {
            var document = CallApiSafe(new Func<Document>(() => _api.GetDocument(_authToken, _actualBoxId, messageId, entityId)));
            return document;
        }

        public void SendReceipt(string messageId, string entityId, Diadoc.Api.DataXml.UniversalSigner.Signer signerContent = null)
        {
            var cryptoUtil = new UtilitesLibrary.Service.CryptoUtil(_certificate);

            if (signerContent == null)
            {
                var firstMiddleName = cryptoUtil.ParseCertAttribute(_certificate.Subject, "G");
                string signerFirstName = firstMiddleName.IndexOf(" ") > 0 ? firstMiddleName.Substring(0, firstMiddleName.IndexOf(" ")) : string.Empty;
                string signerPatronymic = firstMiddleName.IndexOf(" ") >= 0 && firstMiddleName.Length > firstMiddleName.IndexOf(" ") + 1 ? firstMiddleName.Substring(firstMiddleName.IndexOf(" ") + 1) : string.Empty;

                var position = cryptoUtil.ParseCertAttribute(_certificate.Subject, "T");

                signerContent = new Diadoc.Api.DataXml.UniversalSigner.Signer()
                {
                    Fio = new Diadoc.Api.DataXml.UniversalSigner.Fio
                    {
                        FirstName = signerFirstName,
                        LastName = cryptoUtil.ParseCertAttribute(_certificate.Subject, "SN"),
                        MiddleName = signerPatronymic
                    },
                    Position = new Diadoc.Api.DataXml.UniversalSigner.SignerPosition()
                    {
                        PositionSource = Diadoc.Api.DataXml.UniversalSigner.SignerPositionPositionSource.Manual,
                        Value = string.IsNullOrEmpty(position) ? "Сотрудник с правом подписи" : position
                    },
                    SignerStatusSpecified = true,
                    SignerStatus = Diadoc.Api.DataXml.UniversalSigner.SignerSignerStatus.Item1,
                    SignatureTypeSpecified = true,
                    SignatureType = Diadoc.Api.DataXml.UniversalSigner.SignerSignatureType.Item1,
                    SignerPowersConfirmationMethod = Diadoc.Api.DataXml.UniversalSigner.SignerSignerPowersConfirmationMethod.Item1,
                    SigningDate = DateTime.Now.ToString("dd.MM.yyyy")
                };
            }

            var receipt = _api.GenerateReceiptXmlV2(_authToken, _actualBoxId, new Diadoc.Api.Proto.Invoicing.ReceiptGenerationRequestV2
            {
                MessageId = messageId,
                AttachmentId = entityId,
                SignerContent = signerContent.SerializeToXml()
            });

            var receiptAttachment = new ReceiptAttachment
            {
                ParentEntityId = entityId,
                SignedContent = new SignedContent
                {
                    Content = receipt.Content,
                    Signature = cryptoUtil.Sign(receipt.Content, true)
                }
            };

            var postMessage = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            postMessage.AddReceipt(receiptAttachment);

            var messagePatch = CallApiSafe(new Func<MessagePatch>(() => _api.PostMessagePatchV4(_authToken, postMessage)));
        }

        public void SendInvoiceCorrectionDocument(string messageId, string entityId, byte[] fileBytes, byte[] signature, PowerOfAttorneyToPost powerOfAttorney = null)
        {
            var invoiceCorrectionAttachment = new CorrectionRequestAttachment()
            {
                ParentEntityId = entityId,
                SignedContent = new SignedContent
                {
                    Content = fileBytes,
                    Signature = signature
                }
            };

            if (powerOfAttorney != null)
                invoiceCorrectionAttachment.SignedContent.PowerOfAttorney = powerOfAttorney;

            var postMessage = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            postMessage.AddCorrectionRequest(invoiceCorrectionAttachment);

            var messagePatch = CallApiSafe(new Func<MessagePatch>(() => _api.PostMessagePatchV4(_authToken, postMessage)));
        }

        public void SendRejectionDocument(string messageId, string entityId, byte[] fileBytes, byte[] signature, PowerOfAttorneyToPost powerOfAttorney = null)
        {
            var signatureRejectionAttachment = new XmlSignatureRejectionAttachment()
            {
                ParentEntityId = entityId,
                SignedContent = new SignedContent
                {
                    Content = fileBytes,
                    Signature = signature
                }
            };

            if (powerOfAttorney != null)
                signatureRejectionAttachment.SignedContent.PowerOfAttorney = powerOfAttorney;

            var postMessage = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            postMessage.AddXmlSignatureRejection(signatureRejectionAttachment);

            var messagePatch = CallApiSafe(new Func<MessagePatch>(() => _api.PostMessagePatchV4(_authToken, postMessage)));
        }

        public void SendRevocationDocument(string messageId, string entityId, byte[] fileBytes, byte[] signature, PowerOfAttorneyToPost powerOfAttorney = null)
        {
            var signatureAttachment = new RevocationRequestAttachment()
            {
                ParentEntityId = entityId,
                SignedContent = new SignedContent
                {
                    Content = fileBytes,
                    Signature = signature
                }
            };

            if (powerOfAttorney != null)
                signatureAttachment.SignedContent.PowerOfAttorney = powerOfAttorney;

            var postMessage = new MessagePatchToPostV2
            {
                BoxId = _actualBoxId,
                MessageId = messageId
            };

            postMessage.AddRevocationRequest(signatureAttachment);
            var messagePatch = CallApiSafe(new Func<MessagePatch>(() => _api.PostMessagePatchV4(_authToken, postMessage)));
        }

        public List<Document> GetDocuments(string filterCategory, DateTime? dateFrom = null, DateTime? dateTo = null)
        {
            if (dateFrom == null && _config.EdoLastDocDateTimeByInn.ContainsKey(_orgCertInn))
                dateFrom = _config.EdoLastDocDateTimeByInn[_orgCertInn];

            var documents = new List<Document>();
            int? totalCount = null;
            string afterIndexKey = null;
            bool hasNextPage = true;

            do
            {
                int count;

                if (totalCount == null)
                    count = 100;
                else
                    count = totalCount.Value - documents.Count > 100 ? 100 : totalCount.Value - documents.Count;

                var documentsFilter = new DocumentsFilter
                {
                    BoxId = _actualBoxId,
                    FilterCategory = filterCategory,
                    TimestampFrom = dateFrom,
                    TimestampTo = dateTo,
                    Count = count
                };

                if (!string.IsNullOrEmpty(afterIndexKey))
                    documentsFilter.AfterIndexKey = afterIndexKey;

                var documentsList = CallApiSafe(new Func<DocumentList>(() => _api.GetDocuments(_authToken, documentsFilter)));

                hasNextPage = documentsList.HasMoreResults;

                if (totalCount == null && !hasNextPage)
                {
                    totalCount = documents.Count + (documentsList?.TotalCount ?? 0);
                }
                else if (hasNextPage)
                    totalCount = null;

                if (documentsList?.Documents != null && documentsList.Documents.Count > 0)
                {
                    afterIndexKey = documentsList.Documents.LastOrDefault()?.IndexKey;
                    documents.AddRange(documentsList.Documents);
                }

            } while (hasNextPage || documents.Count < (totalCount ?? 0));

            return documents;
        }

        public List<Document> GetDocumentsByMessageId(string messageId)
        {
            var documentsList = CallApiSafe(new Func<DocumentList>(() => _api.GetDocumentsByMessageId(_authToken, _actualBoxId, messageId)));
            return documentsList.Documents;
        }

        public Message GetMessage(string messageId, string entityId, bool includedContent = false)
        {
            var message = CallApiSafe(new Func<Message>(() => _api.GetMessageV6(_authToken, _actualBoxId, messageId, entityId, false, includedContent)));
            return message;
        }

        public PrintFormContent GetPrintForm(string messageId, string entityId)
        {
            PrintFormResult printResult = null;
            var indx = 15;

            while (printResult?.Content == null && indx-- > 0)
            {
                printResult = _api.GeneratePrintForm(_authToken, _actualBoxId, messageId, entityId);
            }

            if (printResult?.Content == null)
                throw new Exception("Не удалось получить печатную форму документа");

            return printResult.Content;
        }

        public void SaveEdoLastDateTime(DateTime dateTime)
        {
            if (_config.EdoLastDocDateTimeByInn.ContainsKey(_orgCertInn))
                _config.EdoLastDocDateTimeByInn[_orgCertInn] = dateTime;
            else
                _config.EdoLastDocDateTimeByInn.Add(_orgCertInn, dateTime);

            _config.Save(_config, Config.ConfFileName);
        }

        /// <summary>
		/// Получить токен аутентификации
		/// </summary>
		public bool Authenticate(X509Certificate2 cert = null, string orgCertInn = null)
        {
            if (cert != null)
                _certificate = cert;
            else
                _certificate = new X509Certificate2(System.IO.File.ReadAllBytes(_config.CertFullPath));

            _cache = new DiadocEdoTokenCache().Load(_certificate.Thumbprint);

            if (_cache != null && !IsTokenExpired)
            {
                if (!string.IsNullOrEmpty(orgCertInn))
                    _orgCertInn = orgCertInn;
                else
                    _orgCertInn = new UtilitesLibrary.Service.CryptoUtil().GetOrgInnFromCertificate(_certificate);

                var myOrg = GetMyOrganizationByInnKpp(_orgCertInn);

                if (myOrg == null)
                    throw new Exception("Не найдена организация, соответствующая самому сертификату подписанта.");

                _actualBoxId = myOrg.Boxes.First().BoxId;
                _actualBoxIdGuid = myOrg.Boxes.First().BoxIdGuid;

                return true;
            }
            if (_cache == null || IsTokenExpired)
            {
                string authToken;

                authToken = (string)CallApiSafe(new Func<object>(() => _api.Authenticate(_certificate.RawData)));

                if (string.IsNullOrEmpty(authToken))
                    return false;

                if(string.IsNullOrEmpty(orgCertInn))
                    orgCertInn = new UtilitesLibrary.Service.CryptoUtil().GetOrgInnFromCertificate(_certificate);

                _cache = new DiadocEdoTokenCache(authToken, $"Certificate, Serial Number {_certificate.SerialNumber}", _cache?.PartyId ?? "");

                var myOrg = GetMyOrganizationByInnKpp(orgCertInn);

                if (myOrg == null)
                    throw new Exception("Не найдена организация, соответствующая самому сертификату подписанта.");

                _orgCertInn = orgCertInn;
                _actualBoxId = myOrg.Boxes.First().BoxId;
                _actualBoxIdGuid = myOrg.Boxes.First().BoxIdGuid;
                _cache.Save(_cache, _certificate.Thumbprint);

                return true;
            }
            return false;
        }

        private TOut CallApiSafe<TOut>(Func<TOut> CallingDelegate) where TOut : new()
        {
            TOut ret;
            int tries = 15;
            Exception ex = null;

            while (tries-- >= 0)
            {
                try
                {
                    ret = CallingDelegate.Invoke();
                    return ret;
                }
                catch (System.Net.WebException webEx)
                {
                    ex = webEx;
                }
                catch (Exception e)
                {
                    ex = e;
                }
            }

            if (ex != null)
                throw ex;

            throw new Exception("метод не получилось вызвать более 15 раз");
        }
    }
}
