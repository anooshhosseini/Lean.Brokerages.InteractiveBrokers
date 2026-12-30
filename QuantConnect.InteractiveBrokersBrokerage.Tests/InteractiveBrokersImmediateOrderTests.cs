/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using IBApi;
using NUnit.Framework;
using QuantConnect.Brokerages;
using QuantConnect.Brokerages.InteractiveBrokers;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Util;
using IB = QuantConnect.Brokerages.InteractiveBrokers.Client;
using Order = QuantConnect.Orders.Order;

namespace QuantConnect.Tests.Brokerages.InteractiveBrokers
{
    /// <summary>
    /// IB cancels what an immediate or cancel order doesn't fill right away, and that status can arrive before the commission reports of the
    /// fills. The algorithm must get the cancel last, else it would see an order which is over and got nothing, and could send it again.
    /// </summary>
    [TestFixture]
    public class InteractiveBrokersImmediateOrderTests
    {
        private const int IbOrderId = 605;

        private static readonly Contract Aapl = new() { Symbol = "AAPL", SecType = IB.SecurityType.Stock, Exchange = "SMART", Currency = "USD" };

        private OrderProvider _orderProvider;
        private InteractiveBrokersBrokerage _brokerage;
        private List<(OrderStatus Status, decimal FilledSoFar)> _events;
        private List<BrokerageMessageEvent> _messages;

        [SetUp]
        public void SetUp()
        {
            _orderProvider = new OrderProvider();
            _brokerage = new InteractiveBrokersBrokerage();
            var client = new IB.InteractiveBrokersClient(new EReaderMonitorSignal());
            Set(client, "<ClientSocket>k__BackingField", new ConnectedClientSocket(client));
            Set(_brokerage, "_client", client);
            Set(_brokerage, "_account", "DU1234567");
            Set(_brokerage, "_orderProvider", _orderProvider);
            Set(_brokerage, "_symbolMapper", new InteractiveBrokersSymbolMapper(Composer.Instance.GetPart<IMapFileProvider>()));

            _events = new();
            _messages = new();
            _brokerage.Message += (_, message) => _messages.Add(message);
            _brokerage.OrdersStatusChanged += (_, orderEvents) =>
            {
                foreach (var orderEvent in orderEvents)
                {
                    _orderProvider.HandleOrderEvent(orderEvent);
                    lock (_events)
                    {
                        _events.Add((orderEvent.Status, _orderProvider.GetOrderTicket(orderEvent.OrderId).QuantityFilled));
                    }
                }
            };
        }

        [TearDown]
        public void TearDown()
        {
            _brokerage.Dispose();
        }

        // E: execution, R: its commission report, C: the cancel, all of them for an order which got 4 and 3 out of 10
        [TestCase("E1 R1 E2 R2 C")]
        [TestCase("E1 R1 E2 C R2")]
        [TestCase("E1 E2 C R1 R2")]
        [TestCase("E1 E2 C R2 R1")]
        [TestCase("E1 E2 C C R2 C R1 C")]
        [TestCase("C E1 R1 E2 R2")]
        [TestCase("C R1 E1 R2 E2")]
        [TestCase("E1 R1 C E2 R2")]
        public void CancelWaitsForTheFills(string sequence)
        {
            foreach (var direction in new[] { 1, -1 })
            {
                SetUp();
                AddOrder(10 * direction, TimeInForce.ImmediateOrCancel);
                Status(IB.OrderStatus.Submitted, 0);

                Send(sequence, direction);

                Assert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.PartiallyFilled, OrderStatus.Canceled }, _events.Select(x => x.Status));
                Assert.AreEqual(7 * direction, _events.Last().FilledSoFar);
                Assert.IsEmpty(_messages);
            }
        }

        [TestCase("ImmediateOrCancel")]
        [TestCase("FillOrKill")]
        public void CancelWithoutFillsIsNotDelayed(string timeInForce)
        {
            AddOrder(10, timeInForce == "FillOrKill" ? TimeInForce.FillOrKill : TimeInForce.ImmediateOrCancel);

            Status(IB.OrderStatus.Cancelled, 0);

            Assert.AreEqual(new[] { (OrderStatus.Canceled, 0m) }, _events);
        }

        [Test]
        public void CompleteFillIsNotAffected()
        {
            AddOrder(7, TimeInForce.ImmediateOrCancel);

            Status(IB.OrderStatus.Submitted, 0);
            Send("E1 E2 R1 R2", 1);
            Status(IB.OrderStatus.Filled, 7);

            Assert.AreEqual(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, 4m), (OrderStatus.Filled, 7m) }, _events);
        }

        [Test]
        public void CancelDoesNotWaitForever()
        {
            Set(_brokerage, "_cancelWaitingForFillsTimeout", TimeSpan.FromMilliseconds(200));
            AddOrder(10, TimeInForce.ImmediateOrCancel);

            // the second report never comes
            Send("E1 E2 C R1", 1);
            Assert.AreEqual(new[] { (OrderStatus.PartiallyFilled, 4m) }, _events);

            Assert.IsTrue(SpinWait.SpinUntil(() => { lock (_events) { return _events.Count == 2; } }, TimeSpan.FromSeconds(10)));
            Assert.AreEqual((OrderStatus.Canceled, 4m), _events[1]);
            Assert.AreEqual(BrokerageMessageType.Warning, _messages.Single().Type);
            StringAssert.Contains("after filling 7, but only the fills for 4 arrived", _messages.Single().Message);
        }

        [Test]
        public void OtherOrdersAreNotAffected()
        {
            AddOrder(10, TimeInForce.Day);

            Send("E1 R1 E2 C", 1);

            Assert.AreEqual(new[] { (OrderStatus.PartiallyFilled, 4m), (OrderStatus.Canceled, 4m) }, _events);
        }

        private void AddOrder(decimal quantity, TimeInForce timeInForce)
        {
            var order = new LimitOrder(Symbols.AAPL, quantity, 300m, new DateTime(2026, 12, 29), properties: new InteractiveBrokersOrderProperties { TimeInForce = timeInForce });
            // assigns the Lean order id
            _orderProvider.Add(order);
            order.BrokerId.Add(IbOrderId.ToStringInvariant());
        }

        private void Send(string sequence, int direction)
        {
            foreach (var step in sequence.Split(' '))
            {
                var second = step.EndsWith('2');
                switch (step[0])
                {
                    case 'E':
                        Call("HandleExecutionDetails", new IB.ExecutionDetailsEventArgs(1, Aapl, new Execution
                        {
                            OrderId = IbOrderId,
                            ExecId = second ? "0002" : "0001",
                            AcctNumber = "DU1234567",
                            Side = direction > 0 ? "BOT" : "SLD",
                            Shares = second ? 3 : 4,
                            CumQty = second ? 7 : 4,
                            Price = 300
                        }));
                        break;
                    case 'R':
                        Call("HandleCommissionReport", new IB.CommissionReportEventArgs(new CommissionAndFeesReport { ExecId = second ? "0002" : "0001", CommissionAndFees = 1, Currency = "USD" }));
                        break;
                    default:
                        Status(IB.OrderStatus.Cancelled, 7);
                        break;
                }
            }
        }

        private void Status(string status, int filled)
        {
            Call("HandleOrderStatusUpdates", new IB.OrderStatusEventArgs(IbOrderId, status, filled, 10 - filled, 300, 1, 0, 300, 0, "", 0));
        }

        private void Call(string handler, object eventArgs)
        {
            typeof(InteractiveBrokersBrokerage).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(_brokerage, new[] { null, eventArgs });
        }

        private static void Set(object instance, string field, object value)
        {
            instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, value);
        }

        /// <summary>
        /// An IB client socket that reports itself connected, without a gateway
        /// </summary>
        private class ConnectedClientSocket : EClientSocket
        {
            public ConnectedClientSocket(EWrapper wrapper) : base(wrapper, new EReaderMonitorSignal())
            {
                isConnected = true;
            }
        }
    }
}
