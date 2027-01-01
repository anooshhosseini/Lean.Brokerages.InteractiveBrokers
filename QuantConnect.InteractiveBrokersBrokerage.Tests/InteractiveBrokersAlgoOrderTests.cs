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
using IBApi;
using NUnit.Framework;
using QuantConnect.Algorithm;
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
    /// Offline tests for the orders worked by an IB algo, limit on open, limit on close, MidPrice, immediate or cancel and fill or kill orders, and the open orders found at IB when an algorithm starts
    /// </summary>
    [TestFixture]
    public class InteractiveBrokersAlgoOrderTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly Contract Spy = new() { Symbol = "SPY", SecType = IB.SecurityType.Stock, Exchange = "SMART", Currency = "USD" };

        [TestCase(OrderType.Market, "MKT")]
        [TestCase(OrderType.Limit, "LMT")]
        public void AlgoIsSentAndSurvivesARestart(OrderType orderType, string expectedIbOrderType)
        {
            var brokerage = CreateBrokerage();
            var properties = new InteractiveBrokersOrderProperties
            {
                TimeInForce = TimeInForce.Day,
                AlgoStrategy = "Vwap",
                AlgoParameters = new() { ["maxPctVol"] = "0.1", ["noTakeLiq"] = "1" }
            };

            var ibOrder = ToIb(brokerage, CreateOrder(orderType, properties));

            Assert.AreEqual(expectedIbOrderType, ibOrder.OrderType);
            Assert.AreEqual("DAY", ibOrder.Tif);
            Assert.AreEqual("Vwap", ibOrder.AlgoStrategy);
            CollectionAssert.AreEqual(new[] { "maxPctVol=0.1", "noTakeLiq=1" }, ibOrder.AlgoParams.Select(x => $"{x.Tag}={x.Value}"));

            // a restart: the order is rebuilt from what IB reports. An update sends the whole order again, so it has to keep the algo
            var rebuilt = ToLean(brokerage, ibOrder).Single();
            Assert.AreEqual(orderType, rebuilt.Type);
            var update = ToIb(brokerage, rebuilt);
            Assert.AreEqual("DAY", update.Tif);
            Assert.AreEqual("Vwap", update.AlgoStrategy);
            CollectionAssert.AreEqual(new[] { "maxPctVol=0.1", "noTakeLiq=1" }, update.AlgoParams.Select(x => $"{x.Tag}={x.Value}"));
        }

        [Test]
        public void LimitOnOpenIsSentAndSurvivesARestart()
        {
            var brokerage = CreateBrokerage();
            var properties = new InteractiveBrokersOrderProperties { TimeInForce = TimeInForce.OnOpen, OutsideRegularTradingHours = true };

            var ibOrder = ToIb(brokerage, CreateOrder(OrderType.Limit, properties));

            Assert.AreEqual("LMT", ibOrder.OrderType);
            Assert.AreEqual("OPG", ibOrder.Tif);
            Assert.AreEqual(100d, ibOrder.LmtPrice);
            // the opening auction is part of the regular session
            Assert.IsFalse(ibOrder.OutsideRth);

            // a restart, or an order placed in TWS: an update sends the whole order again and must not make it good til canceled
            var rebuilt = ToLean(brokerage, ibOrder).Single();
            Assert.AreEqual(OrderType.Limit, rebuilt.Type);
            Assert.AreEqual(TimeInForce.OnOpen, rebuilt.TimeInForce);
            Assert.AreEqual("OPG", ToIb(brokerage, rebuilt).Tif);
        }

        [Test]
        public void MarketOnOpenIsNotAffected()
        {
            var brokerage = CreateBrokerage();
            var ibOrder = ToIb(brokerage, new MarketOnOpenOrder(Symbols.SPY, 10, new DateTime(2026, 12, 24, 15, 0, 0)));
            Assert.AreEqual("MKT", ibOrder.OrderType);
            Assert.AreEqual("OPG", ibOrder.Tif);

            var rebuilt = ToLean(brokerage, ibOrder).Single();
            Assert.AreEqual(OrderType.MarketOnOpen, rebuilt.Type);
            Assert.AreEqual(TimeInForce.GoodTilCanceled, rebuilt.TimeInForce);
        }

        [Test]
        public void LimitOnCloseIsSentAndSurvivesARestart()
        {
            var brokerage = CreateBrokerage();
            var properties = new InteractiveBrokersOrderProperties { TimeInForce = TimeInForce.OnClose, OutsideRegularTradingHours = true };

            var ibOrder = ToIb(brokerage, CreateOrder(OrderType.Limit, properties));

            // unlike on open orders it's an order type, and IB only accepts it with the day time in force
            Assert.AreEqual("LOC", ibOrder.OrderType);
            Assert.AreEqual("DAY", ibOrder.Tif);
            Assert.AreEqual(100d, ibOrder.LmtPrice);
            // the closing auction is part of the regular session
            Assert.IsFalse(ibOrder.OutsideRth);

            // a restart, or an order placed in TWS: an update sends the whole order again and must not make it a day limit order
            var rebuilt = ToLean(brokerage, ibOrder).Single();
            Assert.AreEqual(OrderType.Limit, rebuilt.Type);
            Assert.AreEqual(100m, ((LimitOrder)rebuilt).LimitPrice);
            Assert.AreEqual(TimeInForce.OnClose, rebuilt.TimeInForce);
            var update = ToIb(brokerage, rebuilt);
            Assert.AreEqual("LOC", update.OrderType);
            Assert.AreEqual("DAY", update.Tif);
        }

        [Test]
        public void MarketOnCloseIsNotAffected()
        {
            var brokerage = CreateBrokerage();
            var ibOrder = ToIb(brokerage, new MarketOnCloseOrder(Symbols.SPY, 10, new DateTime(2026, 12, 24, 15, 0, 0)));
            Assert.AreEqual("MOC", ibOrder.OrderType);
            Assert.AreEqual("DAY", ibOrder.Tif);

            var rebuilt = ToLean(brokerage, ibOrder).Single();
            Assert.AreEqual(OrderType.MarketOnClose, rebuilt.Type);
            Assert.AreEqual(TimeInForce.Day, rebuilt.TimeInForce);
        }

        [Test]
        public void MidPriceIsSentAndSurvivesARestart()
        {
            var brokerage = CreateBrokerage();
            foreach (var (timeInForce, expectedTif) in new[] { (TimeInForce.Day, "DAY"), (TimeInForce.GoodTilCanceled, "GTC") })
            {
                var ibOrder = ToIb(brokerage, CreateOrder(OrderType.Limit, new InteractiveBrokersOrderProperties { TimeInForce = timeInForce, MidPrice = true }));

                Assert.AreEqual("MIDPRICE", ibOrder.OrderType);
                Assert.AreEqual(expectedTif, ibOrder.Tif);
                // the price cap
                Assert.AreEqual(100d, ibOrder.LmtPrice);
                Assert.IsFalse(ibOrder.OutsideRth);

                // a restart, or an order placed in TWS: an update sends the whole order again and must not make it a plain limit order at the cap
                var rebuilt = ToLean(brokerage, ibOrder).Single();
                Assert.AreEqual(OrderType.Limit, rebuilt.Type);
                Assert.AreEqual(100m, ((LimitOrder)rebuilt).LimitPrice);
                Assert.IsTrue(((InteractiveBrokersOrderProperties)rebuilt.Properties).MidPrice);
                var update = ToIb(brokerage, rebuilt);
                Assert.AreEqual("MIDPRICE", update.OrderType);
                Assert.AreEqual(expectedTif, update.Tif);
                Assert.AreEqual(100d, update.LmtPrice);
            }
        }

        [TestCase(0d)]
        [TestCase(double.MaxValue)]
        public void MidPriceWithoutAPriceCapIsIgnoredWithAWarning(double limitPrice)
        {
            var brokerage = CreateBrokerage();
            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, message) => messages.Add(message);

            var orders = ToLean(brokerage, new IBApi.Order { OrderId = 7, Action = "BUY", TotalQuantity = 5, OrderType = "MIDPRICE", LmtPrice = limitPrice, Tif = "DAY" });

            Assert.AreEqual(0, orders.Count);
            Assert.AreEqual(1, messages.Count);
            StringAssert.Contains("'MIDPRICE'", messages[0].Message);
        }

        [TestCase(-10, "SELL")]
        [TestCase(10, "BUY")]
        public void TrailingStopLimitIsSentAndSurvivesARestart(int quantity, string expectedAction)
        {
            var brokerage = CreateBrokerage();
            var time = new DateTime(2026, 12, 24, 15, 0, 0);
            var ibOrder = ToIb(brokerage, new TrailingStopOrder(Symbols.SPY, quantity, 95m, 5m, false, time,
                properties: new InteractiveBrokersOrderProperties { TimeInForce = TimeInForce.Day, TrailingStopLimitOffset = 0.25m }));

            void AssertOrder(IBApi.Order order)
            {
                Assert.AreEqual("TRAIL LIMIT", order.OrderType);
                Assert.AreEqual(expectedAction, order.Action);
                Assert.AreEqual("DAY", order.Tif);
                Assert.AreEqual(95d, order.TrailStopPrice);
                Assert.AreEqual(5d, order.AuxPrice);
                Assert.AreEqual(0.25d, order.LmtPriceOffset);
                // IB accepts only one of each pair
                Assert.AreEqual(double.MaxValue, order.LmtPrice);
                Assert.AreEqual(double.MaxValue, order.TrailingPercent);
            }
            AssertOrder(ibOrder);

            // IB reports the limit price too, with or without the offset. An update after a restart must not make it a plain trailing stop
            foreach (var reportsOffset in new[] { true, false })
            {
                ibOrder.LmtPrice = quantity < 0 ? 94.75 : 95.25;
                ibOrder.LmtPriceOffset = reportsOffset ? 0.25 : double.MaxValue;
                var rebuilt = (TrailingStopOrder)ToLean(brokerage, ibOrder).Single();
                Assert.AreEqual(quantity, rebuilt.Quantity);
                Assert.AreEqual(95m, rebuilt.StopPrice);
                Assert.AreEqual(5m, rebuilt.TrailingAmount);
                Assert.IsFalse(rebuilt.TrailingAsPercentage);
                Assert.AreEqual(0.25m, ((InteractiveBrokersOrderProperties)rebuilt.Properties).TrailingStopLimitOffset);
                AssertOrder(ToIb(brokerage, rebuilt));
            }
        }

        [TestCase(-10, "SELL")]
        [TestCase(10, "BUY")]
        public void MarketIfTouchedIsSentAndSurvivesARestart(int quantity, string expectedAction)
        {
            var brokerage = CreateBrokerage();
            foreach (var isMarketIfTouched in new[] { true, false })
            {
                foreach (var (timeInForce, expectedTif) in new[] { (TimeInForce.Day, "DAY"), (TimeInForce.GoodTilCanceled, "GTC") })
                {
                    Order order = new StopMarketOrder(Symbols.SPY, quantity, 95m, new DateTime(2026, 12, 24, 15, 0, 0),
                        properties: new InteractiveBrokersOrderProperties { TimeInForce = timeInForce, MarketIfTouched = isMarketIfTouched });

                    // the second time it's the order rebuilt after a restart: an update must not make it a stop order, which would fill right away
                    for (var i = 0; i < 2; i++)
                    {
                        var ibOrder = ToIb(brokerage, order);
                        Assert.AreEqual(isMarketIfTouched ? "MIT" : "STP", ibOrder.OrderType);
                        Assert.AreEqual(expectedAction, ibOrder.Action);
                        Assert.AreEqual(expectedTif, ibOrder.Tif);
                        Assert.AreEqual(95d, ibOrder.AuxPrice);
                        Assert.AreEqual(double.MaxValue, ibOrder.LmtPrice);
                        Assert.IsFalse(ibOrder.OutsideRth);

                        order = ToLean(brokerage, ibOrder).Single();
                        Assert.AreEqual(OrderType.StopMarket, order.Type);
                        Assert.AreEqual(quantity, order.Quantity);
                        Assert.AreEqual(95m, ((StopMarketOrder)order).StopPrice);
                        Assert.AreEqual(isMarketIfTouched, ((InteractiveBrokersOrderProperties)order.Properties).MarketIfTouched);
                    }
                }
            }
        }

        [Test]
        public void TrailingStopWithoutALimitIsNotAffected()
        {
            var brokerage = CreateBrokerage();
            foreach (var properties in new OrderProperties[] { new InteractiveBrokersOrderProperties(), new OrderProperties() })
            {
                var ibOrder = ToIb(brokerage, new TrailingStopOrder(Symbols.SPY, -10, 95m, 0.05m, true, new DateTime(2026, 12, 24, 15, 0, 0), properties: properties));

                Assert.AreEqual("TRAIL", ibOrder.OrderType);
                Assert.AreEqual(double.MaxValue, ibOrder.LmtPriceOffset);
                Assert.IsNull(((InteractiveBrokersOrderProperties)ToLean(brokerage, ibOrder).Single().Properties).TrailingStopLimitOffset);
            }
        }

        [Test]
        public void ImmediateOrdersAreSentAndSurviveARestart()
        {
            var brokerage = CreateBrokerage();
            foreach (var (timeInForce, expectedTif, outsideRth) in new[] { (TimeInForce.ImmediateOrCancel, "IOC", false), (TimeInForce.ImmediateOrCancel, "IOC", true), (TimeInForce.FillOrKill, "FOK", true) })
            {
                var ibOrder = ToIb(brokerage, CreateOrder(OrderType.Limit, new InteractiveBrokersOrderProperties { TimeInForce = timeInForce, OutsideRegularTradingHours = outsideRth }));

                Assert.AreEqual("LMT", ibOrder.OrderType);
                Assert.AreEqual(expectedTif, ibOrder.Tif);
                Assert.AreEqual(100d, ibOrder.LmtPrice);
                // IB ignores it on them
                Assert.IsFalse(ibOrder.OutsideRth);

                // an order placed in TWS, or a restart at the wrong moment: it must not become a good til canceled one
                var rebuilt = ToLean(brokerage, ibOrder).Single();
                Assert.AreEqual(OrderType.Limit, rebuilt.Type);
                Assert.AreEqual(timeInForce.GetType(), rebuilt.TimeInForce.GetType());
                Assert.AreEqual(expectedTif, ToIb(brokerage, rebuilt).Tif);
            }
        }

        [Test]
        public void OrdersWithoutAnAlgoAreNotAffected()
        {
            var brokerage = CreateBrokerage();
            foreach (var properties in new OrderProperties[] { new InteractiveBrokersOrderProperties(), new OrderProperties() })
            {
                var ibOrder = ToIb(brokerage, CreateOrder(OrderType.Limit, properties));
                Assert.IsTrue(string.IsNullOrEmpty(ibOrder.AlgoStrategy));
                Assert.IsTrue(ibOrder.AlgoParams.IsNullOrEmpty());

                var rebuilt = (InteractiveBrokersOrderProperties)ToLean(brokerage, ibOrder).Single().Properties;
                Assert.IsNull(rebuilt.AlgoStrategy);
                Assert.IsNull(rebuilt.AlgoParameters);
                Assert.IsFalse(rebuilt.MidPrice);
            }
        }

        [Test]
        public void AlgoWithoutParameters()
        {
            var properties = new InteractiveBrokersOrderProperties { AlgoStrategy = "Adaptive", TimeInForce = TimeInForce.Day };
            var ibOrder = ToIb(CreateBrokerage(), CreateOrder(OrderType.Market, properties));

            Assert.AreEqual("Adaptive", ibOrder.AlgoStrategy);
            Assert.AreEqual(0, ibOrder.AlgoParams.Count);
        }

        [TestCase("TRAIL LIMIT")]
        [TestCase("MIT")]
        [TestCase("REL")]
        public void UnsupportedOpenOrderIsIgnoredWithAWarning(string ibOrderType)
        {
            var brokerage = CreateBrokerage();
            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, message) => messages.Add(message);

            var orders = ToLean(brokerage, new IBApi.Order { OrderId = 7, Action = "BUY", TotalQuantity = 5, OrderType = ibOrderType, Tif = "DAY" });

            Assert.AreEqual(0, orders.Count);
            Assert.AreEqual(1, messages.Count);
            Assert.AreEqual(BrokerageMessageType.Warning, messages[0].Type);
            StringAssert.Contains("BUY 5 SPY", messages[0].Message);
            StringAssert.Contains($"'{ibOrderType}'", messages[0].Message);
        }

        private static Order CreateOrder(OrderType orderType, OrderProperties properties)
        {
            return orderType == OrderType.Market
                ? new MarketOrder(Symbols.SPY, 10, new DateTime(2026, 12, 24, 15, 0, 0), properties: properties)
                : new LimitOrder(Symbols.SPY, 10, 100m, new DateTime(2026, 12, 24, 15, 0, 0), properties: properties);
        }

        private static IBApi.Order ToIb(InteractiveBrokersBrokerage brokerage, Order order)
        {
            return (IBApi.Order)typeof(InteractiveBrokersBrokerage)
                .GetMethod("ConvertOrder", Private, null, new[] { typeof(List<Order>), typeof(Contract), typeof(int) }, null)
                .Invoke(brokerage, new object[] { new List<Order> { order }, Spy, 1 });
        }

        private static List<Order> ToLean(InteractiveBrokersBrokerage brokerage, IBApi.Order ibOrder)
        {
            return (List<Order>)typeof(InteractiveBrokersBrokerage)
                .GetMethod("ConvertOrders", Private, null, new[] { typeof(IBApi.Order), typeof(Contract), typeof(OrderState) }, null)
                .Invoke(brokerage, new object[] { ibOrder, Spy, new OrderState { Status = IB.OrderStatus.Submitted } });
        }

        /// <summary>
        /// A brokerage with just enough state to convert orders without a connection to IB
        /// </summary>
        private static InteractiveBrokersBrokerage CreateBrokerage()
        {
            var brokerage = new InteractiveBrokersBrokerage();
            void Set(string field, object value) => typeof(InteractiveBrokersBrokerage).GetField(field, Private).SetValue(brokerage, value);
            Set("_account", "DU1234567");
            Set("_agentDescription", IB.AgentDescription.Individual);
            Set("_algorithm", new QCAlgorithm());
            Set("_symbolMapper", new InteractiveBrokersSymbolMapper(Composer.Instance.GetPart<IMapFileProvider>()));
            brokerage._contractSpecificationService = new IB.ContractSpecificationService(
                (contract, ticker, failIfNotFound) => new ContractDetails { Contract = contract, MinTick = 0.01 });
            return brokerage;
        }
    }
}
