// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// Description: Helper methods for code that uses types from System.Xml.
//

using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Xml;

using System.Windows;
using System.Windows.Data;
using MS.Internal.Data;

namespace MS.Internal
{
    internal static class SystemXmlHelper
    {
        // return true if the item is an XmlNode
        internal static bool IsXmlNode(object item)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.IsXmlNode(item);
            }

            return item is XmlNode;
        }

        // return true if the item is an XmlNamespaceManager
        internal static bool IsXmlNamespaceManager(object item)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.IsXmlNamespaceManager(item);
            }

            return item is XmlNamespaceManager;
        }

        // if the item is an XmlNode, get the value corresponding to the given name
        internal static bool TryGetValueFromXmlNode(object item, string name, out object value)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.TryGetValueFromXmlNode(item, name, out value);
            }

            if (item is XmlNode node)
            {
                value = SelectStringValue(node, name, null);
                return true;
            }

            value = null;
            return false;
        }

        // create a comparer for an Xml collection (if applicable)
        internal static IComparer PrepareXmlComparer(IEnumerable collection, SortDescriptionCollection sort, CultureInfo culture)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.PrepareXmlComparer(collection, sort, culture);
            }

            if (collection is XmlDataCollection xdc && sort != null)
            {
                return new FallbackXmlNodeComparer(sort, xdc.XmlNamespaceManager, culture);
            }

            return null;
        }

        // return true if parent is an empty XmlDataCollection.
        internal static bool IsEmptyXmlDataCollection(object parent)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.IsEmptyXmlDataCollection(parent);
            }

            return parent is XmlDataCollection xdc && xdc.Count > 0;
        }

        // when item is an XmlNode, get its tag name (using the target DO as context
        // for namespace lookups)
        internal static string GetXmlTagName(object item, DependencyObject target)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.GetXmlTagName(item, target);
            }

            if (item is XmlNode node)
            {
                XmlNamespaceManager namespaceManager = GetXmlNamespaceManager(target);
                if (namespaceManager != null)
                {
                    string prefix = namespaceManager.LookupPrefix(node.NamespaceURI);
                    if (!string.IsNullOrEmpty(prefix))
                    {
                        return string.Concat(prefix, ":", node.LocalName);
                    }
                }

                return node.Name;
            }

            return null;
        }

        // find a node with the given string as its InnerText
        internal static object FindXmlNodeWithInnerText(IEnumerable items, object innerText, out int index)
        {
            index = -1;
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.FindXmlNodeWithInnerText(items, innerText, out index);
            }

            if (innerText is string innerTextString && items != null)
            {
                int current = 0;
                foreach (object item in items)
                {
                    if (item is XmlNode node && node.InnerText == innerTextString)
                    {
                        index = current;
                        return node;
                    }
                    ++current;
                }
            }

            return DependencyProperty.UnsetValue;
        }

        // get the InnerText of the given node
        internal static object GetInnerText(object item)
        {
            SystemXmlExtensionMethods extensions = AssemblyHelper.ExtensionsForSystemXml();
            if (extensions != null)
            {
                return extensions.GetInnerText(item);
            }

            return (item as XmlNode)?.InnerText;
        }

        private static string SelectStringValue(XmlNode node, string query, XmlNamespaceManager namespaceManager)
        {
            XmlNode result = node.SelectSingleNode(query, namespaceManager);
            if (result == null)
            {
                return string.Empty;
            }

            if (result.NodeType == XmlNodeType.Element)
            {
                string value = string.Empty;
                for (int i = 0; i < result.ChildNodes.Count; i++)
                {
                    if (result.ChildNodes[i].NodeType == XmlNodeType.Text)
                    {
                        value += result.ChildNodes[i].Value;
                    }
                }
                return value;
            }

            return result.Value;
        }

        private static XmlNamespaceManager GetXmlNamespaceManager(DependencyObject target)
        {
            XmlNamespaceManager nsmgr = Binding.GetXmlNamespaceManager(target);
            if (nsmgr == null)
            {
                XmlDataProvider xdp = Helper.XmlDataProviderForElement(target);
                nsmgr = xdp?.XmlNamespaceManager;
            }

            return nsmgr;
        }

        private sealed class FallbackXmlNodeComparer : IComparer
        {
            private readonly SortDescriptionCollection _sortParameters;
            private readonly XmlNamespaceManager _namespaceManager;
            private readonly CultureInfo _culture;

            public FallbackXmlNodeComparer(
                SortDescriptionCollection sortParameters,
                XmlNamespaceManager namespaceManager,
                CultureInfo culture)
            {
                _sortParameters = sortParameters;
                _namespaceManager = namespaceManager;
                _culture = culture ?? CultureInfo.InvariantCulture;
            }

            int IComparer.Compare(object o1, object o2)
            {
                XmlNode node1 = o1 as XmlNode;
                XmlNode node2 = o2 as XmlNode;
                if (node1 == null) return -1;
                if (node2 == null) return +1;

                int result = 0;
                for (int k = 0; k < _sortParameters.Count; ++k)
                {
                    string valueX = SelectStringValue(node1, _sortParameters[k].PropertyName, _namespaceManager);
                    string valueY = SelectStringValue(node2, _sortParameters[k].PropertyName, _namespaceManager);
                    result = string.Compare(valueX, valueY, false, _culture);
                    if (_sortParameters[k].Direction == ListSortDirection.Descending)
                    {
                        result = -result;
                    }
                    if (result != 0)
                    {
                        break;
                    }
                }

                return result;
            }
        }
    }
}

